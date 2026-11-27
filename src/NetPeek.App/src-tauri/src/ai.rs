// AI 取色的协议适配层：一次「图 + 提示词 → 文本」的请求，按用户选的协议拼 URL、
// 鉴权头、请求体，再从各家响应里把文本抠出来。提示词与 JSON 契约留在 theme.js，
// 这里不懂主题，只懂协议。
//
// 协议划分与命名照搬 cc-switch 的 apiFormat（anthropic / openai_chat /
// openai_responses / gemini_native），拼接规则也对齐它的 build_url：去尾斜杠、
// 纯 origin 自动补 /v1、/v1/v1 去重、用户填了完整端点就不再追加；另给一个
// 「完整 URL」开关兜底那些路径不守规矩的网关。
//
// 为什么从前端 fetch 挪到后端：①webview 里 fetch 受 CORS 管，Anthropic 要额外的
// 浏览器直连头，国内厂商的 /anthropic 兼容端点是否回 CORS 头没有保证，前端无从补救；
// ②Key 不再出现在 webview 的网络请求里。命令只接受「协议 + 端点 + 模型」这种结构化
// 输入，不是通用 HTTP 代理——页面里就算被注入脚本，也拿不到任意请求的能力。

use std::net::IpAddr;
use std::time::{Duration, Instant};

use base64::Engine;
use reqwest::header::{HeaderMap, HeaderName, HeaderValue, CONTENT_TYPE};
use reqwest::Url;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};

/// 生成配色一次请求的总时限。原前端实现是 60s；多模态 + 思考型模型实测会更久。
const GENERATE_TIMEOUT: Duration = Duration::from_secs(90);
const TEST_TIMEOUT: Duration = Duration::from_secs(30);
const MODELS_TIMEOUT: Duration = Duration::from_secs(20);
/// 响应体上限：配色 JSON 不过几百字节，模型列表（OpenRouter 全量）约 1MB。
const MAX_BODY: usize = 8 * 1024 * 1024;
const ANTHROPIC_VERSION: &str = "2023-06-01";

#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize, Serialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum Protocol {
    #[default]
    OpenaiChat,
    OpenaiResponses,
    Anthropic,
    GeminiNative,
}

/// Anthropic 协议的鉴权头。官方只认 x-api-key；第三方兼容端点有的只认 Bearer
///（cc-switch 里对应 `ANTHROPIC_AUTH_TOKEN`）。auto = 官方域名发 x-api-key，
/// 其余两个都发——两个头同时带不会被拒，比让用户猜对一个省事。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum AuthHeader {
    #[default]
    Auto,
    XApiKey,
    Bearer,
}
#[derive(Debug, Clone, Deserialize, Default)]
#[serde(rename_all = "camelCase", default)]
pub struct Provider {
    pub protocol: Protocol,
    /// 用户填的接口地址：通常是 base（https://api.openai.com/v1），
    /// `full_url` 打开时是完整端点，原样使用。
    pub endpoint: String,
    pub full_url: bool,
    pub api_key: String,
    pub model: String,
    pub auth_header: AuthHeader,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Op {
    Generate,
    Models,
}

// ---------- URL ----------

/// 校验并解析接口地址。明文 http 只放行本机与局域网（Ollama / LM Studio / 内网网关）：
/// Key 走明文跨公网等于公开它。
fn parse_endpoint(raw: &str) -> Result<Url, String> {
    let raw = raw.trim();
    if raw.is_empty() {
        return Err("请填写接口地址".into());
    }
    let url = Url::parse(raw).map_err(|_| format!("接口地址不是有效的 URL：{raw}"))?;
    match url.scheme() {
        "https" => {}
        "http" if is_local_host(&url) => {}
        "http" => return Err("明文 http 只允许本机或局域网地址，公网接口请使用 https".into()),
        _ => return Err("接口地址必须以 https:// 或 http:// 开头".into()),
    }
    if url.host_str().is_none() {
        return Err("接口地址缺少主机名".into());
    }
    Ok(url)
}

fn is_local_host(url: &Url) -> bool {
    let Some(host) = url.host_str() else { return false };
    if host.eq_ignore_ascii_case("localhost") {
        return true;
    }
    match host.trim_matches(['[', ']']).parse::<IpAddr>() {
        Ok(IpAddr::V4(ip)) => ip.is_loopback() || ip.is_private() || ip.is_link_local(),
        Ok(IpAddr::V6(ip)) => {
            ip.is_loopback()
                || (ip.segments()[0] & 0xfe00) == 0xfc00 // fc00::/7 唯一本地
                || (ip.segments()[0] & 0xffc0) == 0xfe80 // fe80::/10 链路本地
        }
        Err(_) => false,
    }
}

/// 去掉末尾所有 `/`；纯 origin 时返回空串。
fn trimmed_path(url: &Url) -> String {
    url.path().trim_end_matches('/').to_string()
}

fn with_path(url: &Url, path: &str) -> String {
    let mut u = url.clone();
    u.set_path(path);
    u.set_query(None);
    u.set_fragment(None);
    let mut s = u.to_string();
    // 循环去重 /v1/v1：用户填了 .../v1 而规则又补了一段 /v1 的情形（cc-switch 同款）
    while s.contains("/v1/v1") {
        s = s.replace("/v1/v1", "/v1");
    }
    s
}

/// `OpenAI` 兼容两种协议的拼接：已含端点 → 原样；纯 origin → 补 /v1；其余直接拼。
/// 「其余」覆盖了 /v1、/api/paas/v4、/compatible-mode/v1、/v1beta/openai 这类自带版本前缀的 base。
fn join_openai(url: &Url, suffix: &str, op: Op) -> String {
    let path = trimmed_path(url);
    let base = ["/chat/completions", "/responses", "/models"]
        .iter()
        .find_map(|s| path.strip_suffix(s))
        .unwrap_or(&path)
        .to_string();
    let base = if base.is_empty() { "/v1".to_string() } else { base };
    let tail = match op {
        Op::Generate => suffix,
        Op::Models => "/models",
    };
    with_path(url, &format!("{base}{tail}"))
}

/// Anthropic：原生端点是 /v1/messages。第三方兼容地址形如 .../anthropic，要补 /v1/messages；
/// 用户若直接填到 /v1 或 /v1/messages 也认。
fn join_anthropic(url: &Url, op: Op) -> String {
    let path = trimmed_path(url);
    let base = ["/v1/messages", "/v1/models", "/v1"]
        .iter()
        .find_map(|s| path.strip_suffix(s))
        .unwrap_or(&path)
        .to_string();
    let tail = match op {
        Op::Generate => "/v1/messages",
        Op::Models => "/v1/models",
    };
    with_path(url, &format!("{base}{tail}"))
}

/// Gemini：剥掉用户可能带上的 /v1beta、/v1beta/openai、/models/... 等尾巴，
/// 再拼 /v1beta/models/{model}:generateContent（规则对齐 cc-switch 的 `normalize_gemini_base_path`）。
fn join_gemini(url: &Url, model: &str, op: Op) -> Result<String, String> {
    let mut path = trimmed_path(url);
    for marker in ["/v1beta/models/", "/v1/models/", "/models/"] {
        if let Some(i) = path.find(marker) {
            path.truncate(i);
            break;
        }
    }
    for suffix in [
        "/v1beta/openai", "/v1/openai", "/openai", "/v1beta/models", "/v1/models", "/models", "/v1beta", "/v1",
    ] {
        if let Some(p) = path.strip_suffix(suffix) {
            path = p.to_string();
            break;
        }
    }
    match op {
        Op::Models => Ok(with_path(url, &format!("{path}/v1beta/models"))),
        Op::Generate => {
            let model = gemini_model_id(model)?;
            Ok(with_path(url, &format!("{path}/v1beta/models/{model}:generateContent")))
        }
    }
}

/// Gemini 的模型名要拼进 URL 路径：去 models/ 前缀，只认路径安全字符，挡掉 `/` `?` `#` 改写路径。
fn gemini_model_id(model: &str) -> Result<&str, String> {
    let id = model.trim().trim_start_matches("models/");
    if id.is_empty() {
        return Err("请填写模型名".into());
    }
    if !id.chars().all(|c| c.is_ascii_alphanumeric() || matches!(c, '-' | '_' | '.')) {
        return Err(format!("Gemini 模型名只能包含字母、数字和 - _ .：{id}"));
    }
    Ok(id)
}

fn resolve_url(p: &Provider, op: Op) -> Result<String, String> {
    let url = parse_endpoint(&p.endpoint)?;
    if p.full_url {
        return match op {
            Op::Generate => Ok(url.to_string()),
            Op::Models => Err("已开启「完整 URL」，无法推导模型列表地址，请手动填写模型名".into()),
        };
    }
    if url.query().is_some() {
        return Err("接口地址带有查询参数，请开启「完整 URL」后原样填写".into());
    }
    match p.protocol {
        Protocol::OpenaiChat => Ok(join_openai(&url, "/chat/completions", op)),
        Protocol::OpenaiResponses => Ok(join_openai(&url, "/responses", op)),
        Protocol::Anthropic => Ok(join_anthropic(&url, op)),
        Protocol::GeminiNative => join_gemini(&url, &p.model, op),
    }
}

// ---------- 鉴权头 ----------

fn header(name: &'static str, value: &str) -> Result<(HeaderName, HeaderValue), String> {
    let v = HeaderValue::from_str(value).map_err(|_| "API Key 含有非法字符（空格、换行或中文），请重新粘贴".to_string())?;
    Ok((HeaderName::from_static(name), v))
}

fn auth_headers(p: &Provider) -> Result<HeaderMap, String> {
    let key = p.api_key.trim();
    // HeaderValue 允许 0x80 以上的字节，中文全角字符会被当成合法头值发出去、换来一个看不懂的 401；
    // Key 本来就只该是可见 ASCII，在这里直接拦下
    if !key.chars().all(|c| c.is_ascii_graphic()) {
        return Err("API Key 含有非法字符（空格、换行或中文），请重新粘贴".into());
    }
    let mut map = HeaderMap::new();
    let mut put = |pair: (HeaderName, HeaderValue)| {
        map.insert(pair.0, pair.1);
    };
    match p.protocol {
        // 本地模型（Ollama / LM Studio）不要 Key：留空就不发 Authorization
        Protocol::OpenaiChat | Protocol::OpenaiResponses => {
            if !key.is_empty() {
                put(header("authorization", &format!("Bearer {key}"))?);
            }
        }
        Protocol::Anthropic => {
            put(header("anthropic-version", ANTHROPIC_VERSION)?);
            if !key.is_empty() {
                let official = Url::parse(p.endpoint.trim())
                    .ok()
                    .and_then(|u| u.host_str().map(|h| h.eq_ignore_ascii_case("api.anthropic.com")))
                    .unwrap_or(false);
                let (x_api_key, bearer) = match p.auth_header {
                    AuthHeader::XApiKey => (true, false),
                    AuthHeader::Bearer => (false, true),
                    AuthHeader::Auto => (true, !official),
                };
                if x_api_key {
                    put(header("x-api-key", key)?);
                }
                if bearer {
                    put(header("authorization", &format!("Bearer {key}"))?);
                }
            }
        }
        // Gemini 用请求头而不是 ?key=：URL 会进代理与服务端访问日志
        Protocol::GeminiNative => {
            if !key.is_empty() {
                put(header("x-goog-api-key", key)?);
            }
        }
    }
    Ok(map)
}

// ---------- 请求体 ----------

struct Image<'a> {
    data_url: &'a str,
    mime: &'a str,
    base64: &'a str,
}

/// 拆 data URL（data:image/jpeg;base64,xxxx）。Anthropic / Gemini 要分开的 mime 与 base64，
/// `OpenAI` 两种协议直接收整串。
fn parse_image(data_url: &str) -> Result<Image<'_>, String> {
    let rest = data_url.strip_prefix("data:").ok_or("背景图不是 data URL")?;
    let (meta, b64) = rest.split_once(',').ok_or("背景图 data URL 缺少数据段")?;
    let mime = meta.strip_suffix(";base64").ok_or("背景图 data URL 不是 base64 编码")?;
    if !mime.starts_with("image/") {
        return Err(format!("背景图类型不受支持：{mime}"));
    }
    if base64::engine::general_purpose::STANDARD.decode(b64.as_bytes()).is_err() {
        return Err("背景图的 base64 数据损坏".into());
    }
    Ok(Image { data_url, mime, base64: b64 })
}

/// strict = 带上「温度 0.2 + 强制 JSON 输出」这类可选参数。不是每家兼容端点都认
///（有的 400 拒掉 `response_format`，推理模型拒掉非默认 `temperature`），
/// 被 400/422 拒绝时去掉它们重发一次，剩下的约束靠提示词。
fn build_body(p: &Provider, prompt: &str, image: Option<&Image<'_>>, max_tokens: u32, strict: bool) -> Value {
    let model = p.model.trim();
    match p.protocol {
        Protocol::OpenaiChat => {
            let mut content = vec![json!({ "type": "text", "text": prompt })];
            if let Some(img) = image {
                content.push(json!({ "type": "image_url", "image_url": { "url": img.data_url } }));
            }
            let mut body = json!({ "model": model, "messages": [{ "role": "user", "content": content }] });
            if strict {
                body["temperature"] = json!(0.2);
                body["response_format"] = json!({ "type": "json_object" });
            }
            body
        }
        Protocol::OpenaiResponses => {
            let mut content = vec![json!({ "type": "input_text", "text": prompt })];
            if let Some(img) = image {
                content.push(json!({ "type": "input_image", "image_url": img.data_url }));
            }
            let mut body = json!({ "model": model, "input": [{ "role": "user", "content": content }] });
            if strict {
                body["text"] = json!({ "format": { "type": "json_object" } });
            }
            body
        }
        Protocol::Anthropic => {
            // 官方建议图片放在文字前面
            let mut content = Vec::new();
            if let Some(img) = image {
                content.push(json!({
                    "type": "image",
                    "source": { "type": "base64", "media_type": img.mime, "data": img.base64 },
                }));
            }
            content.push(json!({ "type": "text", "text": prompt }));
            let mut body = json!({
                "model": model,
                "max_tokens": max_tokens,
                "messages": [{ "role": "user", "content": content }],
            });
            if strict {
                body["temperature"] = json!(0.2);
            }
            body
        }
        Protocol::GeminiNative => {
            let mut parts = vec![json!({ "text": prompt })];
            if let Some(img) = image {
                parts.push(json!({ "inline_data": { "mime_type": img.mime, "data": img.base64 } }));
            }
            let mut body = json!({ "contents": [{ "role": "user", "parts": parts }] });
            if strict {
                body["generationConfig"] = json!({ "temperature": 0.2, "responseMimeType": "application/json" });
            }
            body
        }
    }
}

// ---------- 响应 ----------

fn join_texts<'a>(items: impl Iterator<Item = &'a str>) -> String {
    items.collect::<Vec<_>>().join("")
}

/// 从各协议的响应里取模型输出的文本。取不到返回 None（由调用方给出可操作的提示）。
fn extract_text(protocol: Protocol, v: &Value) -> Option<String> {
    let text = match protocol {
        // content 可能是字符串，也可能是 [{type:"text",text}] 数组（部分兼容端点）
        Protocol::OpenaiChat => {
            let c = &v["choices"][0]["message"]["content"];
            match c {
                Value::String(s) => s.clone(),
                Value::Array(parts) => join_texts(parts.iter().filter_map(|p| p["text"].as_str())),
                _ => String::new(),
            }
        }
        // output_text 是 SDK 的便捷字段，原始 HTTP 响应里不保证有；按 output[].content[] 兜底
        Protocol::OpenaiResponses => v["output_text"].as_str().map_or_else(
            || {
                let items = v["output"].as_array().map(Vec::as_slice).unwrap_or_default();
                join_texts(
                    items
                        .iter()
                        .filter(|it| it["type"] == "message")
                        .flat_map(|it| it["content"].as_array().map(Vec::as_slice).unwrap_or_default())
                        .filter(|c| c["type"] == "output_text")
                        .filter_map(|c| c["text"].as_str()),
                )
            },
            str::to_string,
        ),
        // 思考型模型会先吐 thinking 块，只取 text 块
        Protocol::Anthropic => {
            let blocks = v["content"].as_array().map(Vec::as_slice).unwrap_or_default();
            join_texts(blocks.iter().filter(|b| b["type"] == "text").filter_map(|b| b["text"].as_str()))
        }
        Protocol::GeminiNative => {
            let parts = v["candidates"][0]["content"]["parts"].as_array().map(Vec::as_slice).unwrap_or_default();
            join_texts(
                parts
                    .iter()
                    .filter(|p| p["thought"] != Value::Bool(true))
                    .filter_map(|p| p["text"].as_str()),
            )
        }
    };
    let text = text.trim().to_string();
    (!text.is_empty()).then_some(text)
}

/// 连接测试只核对非流式响应的协议结构和结果，不要求模型产出可见文本。
fn test_reply(protocol: Protocol, v: &Value) -> Result<String, String> {
    // Responses 的正常响应可以带 error: null；其他非 null 值即使伴随有效内容也算失败。
    if let Some(error) = v.get("error").filter(|e| !e.is_null()) {
        let detail = error["message"]
            .as_str()
            .or_else(|| error.as_str())
            .map_or_else(|| error.to_string(), str::to_string);
        return Err(format!("接口返回错误：{}", truncate(&detail, 240)));
    }
    let failed = |reason: &str| format!("模型请求未成功完成（{}）", truncate(reason, 80));
    let valid = match protocol {
        Protocol::OpenaiChat => {
            let choice = &v["choices"][0];
            if let Some(reason @ ("content_filter" | "error" | "failed")) = choice["finish_reason"].as_str() {
                return Err(failed(reason));
            }
            let message = &choice["message"];
            v.get("object").is_none_or(|kind| kind == "chat.completion")
                && choice.get("finish_reason").is_none_or(|reason| reason.is_null() || reason.is_string())
                && message.get("role").is_none_or(|role| role == "assistant")
                && match message.get("content") {
                    Some(Value::String(_) | Value::Null) => true,
                    Some(Value::Array(parts)) => parts.iter().all(|part| match part["type"].as_str() {
                        Some("text") => part["text"].is_string(),
                        Some("refusal") => part["refusal"].is_string(),
                        _ => false,
                    }),
                    None => {
                        ["reasoning_content", "reasoning", "refusal"].iter().any(|&key| message[key].is_string())
                            || message["tool_calls"].as_array().is_some_and(|calls| {
                                !calls.is_empty() && calls.iter().all(|call| call["function"]["name"].is_string())
                            })
                            || message["function_call"]["name"].is_string()
                    }
                    _ => false,
                }
        }
        Protocol::OpenaiResponses => {
            if let Some(status) = v["status"].as_str() {
                match status {
                    "completed" => {}
                    "incomplete" => {
                        if let Some(reason) = v["incomplete_details"]["reason"].as_str() {
                            if reason != "max_output_tokens" {
                                return Err(failed(reason));
                            }
                        }
                    }
                    _ => return Err(failed(status)),
                }
            }
            // output_text 是便捷字段，单独出现不能证明是 Responses 响应。
            let envelope = v["object"] == "response";
            v.get("object").is_none_or(|kind| kind == "response")
                && v.get("status").is_none_or(Value::is_string)
                && v["output"].as_array().is_some_and(|items| {
                    (!items.is_empty() || envelope || v["status"].is_string())
                        && items.iter().all(|item| match item["type"].as_str() {
                            Some("message") => item["content"].as_array().is_some_and(|parts| {
                                parts.iter().all(|part| match part["type"].as_str() {
                                    Some("output_text") => part["text"].is_string(),
                                    Some("refusal") => part["refusal"].is_string(),
                                    _ => false,
                                })
                            }),
                            Some("reasoning") => item.get("summary").is_none_or(Value::is_array),
                            Some("function_call") => item["name"].is_string(),
                            // 其余非文本项只在明确的 Responses 信封里接受，避免泛认 output 数组。
                            Some(kind) => envelope && !kind.is_empty() && item["id"].is_string(),
                            None => false,
                        })
                })
        }
        Protocol::Anthropic => {
            if let Some(reason @ ("refusal" | "error" | "failed")) = v["stop_reason"].as_str() {
                return Err(failed(reason));
            }
            v.get("type").is_none_or(|kind| kind == "message")
                && v.get("stop_reason").is_none_or(|reason| reason.is_null() || reason.is_string())
                && v["content"].as_array().is_some_and(|blocks| {
                    (!blocks.is_empty() || v["type"] == "message")
                        && blocks.iter().all(|block| match block["type"].as_str() {
                            Some("text") => block["text"].is_string(),
                            Some("thinking") => block["thinking"].is_string(),
                            Some("redacted_thinking") => block["data"].is_string(),
                            Some("tool_use" | "server_tool_use") => block["name"].is_string() && block["input"].is_object(),
                            _ => false,
                        })
                })
        }
        Protocol::GeminiNative => {
            if let Some(reason) = v["promptFeedback"]["blockReason"].as_str() {
                if !matches!(reason, "" | "BLOCK_REASON_UNSPECIFIED") {
                    return Err(empty_reply_hint(protocol, v));
                }
            }
            let candidate = &v["candidates"][0];
            let reason = candidate["finishReason"].as_str();
            if let Some(reason) = reason {
                if !matches!(reason, "STOP" | "MAX_TOKENS" | "FINISH_REASON_UNSPECIFIED") {
                    return Err(failed(reason));
                }
            }
            let content = &candidate["content"];
            candidate.get("finishReason").is_none_or(Value::is_string)
                && v["promptFeedback"].get("blockReason").is_none_or(Value::is_string)
                && match content.get("parts") {
                    Some(Value::Array(parts)) => {
                        (!parts.is_empty() || matches!(reason, Some("STOP" | "MAX_TOKENS")))
                            && parts.iter().all(|part| {
                                part["text"].is_string()
                                    || ["inlineData", "fileData", "functionCall", "executableCode", "codeExecutionResult"]
                                        .iter()
                                        .any(|&key| part[key].is_object())
                            })
                    }
                    // Gemini 可能在思考阶段耗尽预算，只返回终止原因而没有 parts。
                    None => reason == Some("MAX_TOKENS") && (content.is_null() || content.is_object()),
                    _ => false,
                }
        }
    };
    if !valid {
        return Err("接口返回的 JSON 不符合所选协议的响应格式，请检查协议与接口地址是否匹配".into());
    }
    Ok(extract_text(protocol, v).map(|t| truncate(&t, 40)).unwrap_or_default())
}

fn empty_reply_hint(protocol: Protocol, v: &Value) -> String {
    if protocol == Protocol::GeminiNative {
        if let Some(reason) = v["promptFeedback"]["blockReason"].as_str() {
            return format!("请求被 Gemini 安全策略拦截（{reason}）");
        }
    }
    "模型返回了空内容：可能该模型不支持图片输入，或输出被截断。请换一个支持视觉的模型".into()
}

fn truncate(s: &str, max_chars: usize) -> String {
    let s = s.trim();
    if s.chars().count() <= max_chars {
        s.to_string()
    } else {
        format!("{}…", s.chars().take(max_chars).collect::<String>())
    }
}

/// 失败响应翻成一句话：HTTP 状态 + 常见原因 + 服务端给的原文。
/// 四家的错误体都是 { error: { message } } 或 { error: "…" }，个别网关是 { message }。
fn http_error(status: u16, body: &[u8]) -> String {
    let parsed: Option<Value> = serde_json::from_slice(body).ok();
    let detail = parsed
        .as_ref()
        .and_then(|v| {
            v["error"]["message"]
                .as_str()
                .or_else(|| v["error"].as_str())
                .or_else(|| v["message"].as_str())
                .or_else(|| v[0]["error"]["message"].as_str()) // Gemini 偶尔包一层数组
                .map(str::to_string)
        })
        .unwrap_or_else(|| String::from_utf8_lossy(body).to_string());
    let hint = match status {
        401 | 403 => "API Key 无效或没有该模型的权限",
        404 => "接口地址或模型名不对（检查协议是否选对、地址是否多写或少写了路径）",
        413 => "图片过大",
        429 => "请求过于频繁或额度已用完",
        400 | 422 => "请求被拒绝（模型可能不支持图片输入）",
        500..=599 => "服务端出错，稍后重试",
        _ => "请求失败",
    };
    let detail = truncate(&detail, 240);
    if detail.is_empty() {
        format!("HTTP {status}：{hint}")
    } else {
        format!("HTTP {status}：{hint}。服务端信息：{detail}")
    }
}

fn net_error(e: reqwest::Error) -> String {
    if e.is_timeout() {
        "请求超时：网络不通或模型响应太慢".into()
    } else if e.is_connect() {
        "无法连接接口地址（检查地址、网络或代理设置）".into()
    } else {
        // without_url：错误文本里不带 URL，免得 Full URL 模式下的查询参数（可能含 key）进界面
        format!("网络请求失败：{}", e.without_url())
    }
}

// ---------- 发送 ----------

/// 不跟随重定向：3xx 跨域跳转时鉴权头的去留各家实现不一，宁可报错让用户填最终地址。
fn client(timeout: Duration) -> Result<reqwest::Client, String> {
    reqwest::Client::builder()
        .connect_timeout(Duration::from_secs(10))
        .timeout(timeout)
        .redirect(reqwest::redirect::Policy::none())
        .user_agent(concat!("NetPeek/", env!("CARGO_PKG_VERSION")))
        .build()
        .map_err(|e| format!("初始化网络客户端失败：{e}"))
}

async fn read_limited(mut res: reqwest::Response) -> Result<Vec<u8>, String> {
    let mut buf = Vec::new();
    while let Some(chunk) = res.chunk().await.map_err(net_error)? {
        if buf.len() + chunk.len() > MAX_BODY {
            return Err("响应过大，已中止读取".into());
        }
        buf.extend_from_slice(&chunk);
    }
    Ok(buf)
}

struct Reply {
    status: u16,
    body: Vec<u8>,
}

async fn post(c: &reqwest::Client, url: &str, headers: &HeaderMap, body: &Value) -> Result<Reply, String> {
    let res = c
        .post(url)
        .headers(headers.clone())
        .header(CONTENT_TYPE, "application/json")
        .body(body.to_string())
        .send()
        .await
        .map_err(net_error)?;
    let status = res.status();
    if status.is_redirection() {
        return Err(format!("HTTP {}：接口地址发生了跳转，请填写跳转后的最终地址", status.as_u16()));
    }
    Ok(Reply { status: status.as_u16(), body: read_limited(res).await? })
}

/// 发送一次文本（+图）请求：strict 版被 400/422 拒绝时，去掉可选参数重发一次。
async fn complete(
    p: &Provider,
    prompt: &str,
    image: Option<&str>,
    max_tokens: u32,
    strict: bool,
    timeout: Duration,
) -> Result<Value, String> {
    if p.model.trim().is_empty() {
        return Err("请填写模型名".into());
    }
    let url = resolve_url(p, Op::Generate)?;
    let headers = auth_headers(p)?;
    let image = image.map(parse_image).transpose()?;
    let c = client(timeout)?;

    let mut reply = post(&c, &url, &headers, &build_body(p, prompt, image.as_ref(), max_tokens, strict)).await?;
    if strict && matches!(reply.status, 400 | 422) {
        reply = post(&c, &url, &headers, &build_body(p, prompt, image.as_ref(), max_tokens, false)).await?;
    }
    if !(200..300).contains(&reply.status) {
        return Err(http_error(reply.status, &reply.body));
    }
    serde_json::from_slice(&reply.body)
        .map_err(|_| format!("接口返回的不是 JSON（HTTP {}），请检查协议与接口地址是否匹配", reply.status))
}

// ---------- 命令 ----------

/// 生成：返回模型输出的原始文本，JSON 抽取与校验在 theme.js 做（那边握着令牌契约）。
#[tauri::command]
pub async fn ai_complete(provider: Provider, prompt: String, image: Option<String>) -> Result<String, String> {
    let v = complete(&provider, &prompt, image.as_deref(), 4096, true, GENERATE_TIMEOUT).await?;
    extract_text(provider.protocol, &v).ok_or_else(|| empty_reply_hint(provider.protocol, &v))
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct TestResult {
    latency_ms: u64,
    url: String,
    reply: String,
}

/// 测试连接：发一条不带图的最小真实请求，验的是「地址 + 协议 + Key + 模型」整条链路，
/// HTTP 成功后还要确认是所选协议的成功响应；只有思考内容也算通过。
#[tauri::command]
pub async fn ai_test(provider: Provider) -> Result<TestResult, String> {
    let url = resolve_url(&provider, Op::Generate)?;
    let started = Instant::now();
    // max_tokens 只有 Anthropic 必填；给 2048 是为了不低于强制思考的模型的预算下限
    let v = complete(&provider, "Reply with the single word OK.", None, 2048, false, TEST_TIMEOUT).await?;
    let latency_ms = u64::try_from(started.elapsed().as_millis()).unwrap_or(u64::MAX);
    let reply = test_reply(provider.protocol, &v)?;
    Ok(TestResult { latency_ms, url, reply })
}

/// 拉模型列表（cc-switch 的 modelsUrl 同款思路）：模型名迭代太快，预设里写死的默认值
/// 几个月就过期，让用户从自己账号实际可用的列表里挑。
#[tauri::command]
pub async fn ai_models(provider: Provider) -> Result<Vec<String>, String> {
    let url = resolve_url(&provider, Op::Models)?;
    let headers = auth_headers(&provider)?;
    let res = client(MODELS_TIMEOUT)?.get(&url).headers(headers).send().await.map_err(net_error)?;
    let status = res.status().as_u16();
    let body = read_limited(res).await?;
    if !(200..300).contains(&status) {
        return Err(http_error(status, &body));
    }
    let v: Value = serde_json::from_slice(&body).map_err(|_| "模型列表接口返回的不是 JSON".to_string())?;
    let mut ids = parse_models(provider.protocol, &v);
    if ids.is_empty() {
        return Err("接口没有返回任何模型".into());
    }
    ids.sort();
    ids.dedup();
    Ok(ids)
}

fn parse_models(protocol: Protocol, v: &Value) -> Vec<String> {
    let list = |key: &str| v[key].as_array().map(Vec::as_slice).unwrap_or_default().to_vec();
    match protocol {
        // Gemini：{ models: [{ name: "models/x", supportedGenerationMethods: [...] }] }，只留能 generateContent 的
        Protocol::GeminiNative => list("models")
            .iter()
            .filter(|m| {
                m["supportedGenerationMethods"]
                    .as_array()
                    .is_none_or(|ms| ms.iter().any(|x| x == "generateContent"))
            })
            .filter_map(|m| m["name"].as_str())
            .map(|n| n.trim_start_matches("models/").to_string())
            .collect(),
        // OpenAI / Anthropic：{ data: [{ id }] }
        _ => list("data").iter().filter_map(|m| m["id"].as_str()).map(str::to_string).collect(),
    }
}

/// 界面上「实际请求地址」那一行的预览。纯计算、不联网；Gemini 没填模型时用占位符。
#[tauri::command]
pub fn ai_resolve_url(mut provider: Provider) -> Result<String, String> {
    let placeholder = provider.protocol == Protocol::GeminiNative && provider.model.trim().is_empty();
    if placeholder {
        provider.model = "MODEL".into();
    }
    let url = resolve_url(&provider, Op::Generate)?;
    Ok(if placeholder { url.replace("/MODEL:", "/{模型}:") } else { url })
}

#[cfg(test)]
#[allow(clippy::unwrap_used)]
mod tests {
    use super::*;

    fn p(protocol: Protocol, endpoint: &str) -> Provider {
        Provider { protocol, endpoint: endpoint.into(), model: "m-1".into(), api_key: "sk-test".into(), ..Default::default() }
    }

    fn gen(protocol: Protocol, endpoint: &str) -> String {
        resolve_url(&p(protocol, endpoint), Op::Generate).unwrap()
    }

    #[test]
    fn openai_chat_join() {
        use Protocol::OpenaiChat as C;
        assert_eq!(gen(C, "https://api.openai.com/v1"), "https://api.openai.com/v1/chat/completions");
        assert_eq!(gen(C, "https://api.openai.com/v1/"), "https://api.openai.com/v1/chat/completions");
        // 纯 origin 补 /v1
        assert_eq!(gen(C, "https://api.openai.com"), "https://api.openai.com/v1/chat/completions");
        // 自带版本前缀的 base 直接拼，不硬塞 /v1
        assert_eq!(gen(C, "https://open.bigmodel.cn/api/paas/v4"), "https://open.bigmodel.cn/api/paas/v4/chat/completions");
        assert_eq!(
            gen(C, "https://dashscope.aliyuncs.com/compatible-mode/v1"),
            "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions"
        );
        // 用户已经填到完整端点：不重复追加
        assert_eq!(gen(C, "https://api.openai.com/v1/chat/completions"), "https://api.openai.com/v1/chat/completions");
        assert_eq!(gen(C, "http://localhost:11434/v1"), "http://localhost:11434/v1/chat/completions");
    }

    #[test]
    fn openai_responses_and_models_join() {
        use Protocol::OpenaiResponses as R;
        assert_eq!(gen(R, "https://api.openai.com/v1"), "https://api.openai.com/v1/responses");
        assert_eq!(gen(R, "https://api.openai.com"), "https://api.openai.com/v1/responses");
        // 选错协议时用户可能把 chat 端点粘进来：剥掉再换
        assert_eq!(gen(R, "https://api.openai.com/v1/chat/completions"), "https://api.openai.com/v1/responses");
        let models = resolve_url(&p(R, "https://api.openai.com/v1/responses"), Op::Models).unwrap();
        assert_eq!(models, "https://api.openai.com/v1/models");
    }

    #[test]
    fn anthropic_join() {
        use Protocol::Anthropic as A;
        assert_eq!(gen(A, "https://api.anthropic.com"), "https://api.anthropic.com/v1/messages");
        assert_eq!(gen(A, "https://api.anthropic.com/v1"), "https://api.anthropic.com/v1/messages");
        assert_eq!(gen(A, "https://api.anthropic.com/v1/messages"), "https://api.anthropic.com/v1/messages");
        // 国内兼容端点（cc-switch 预设形态）
        assert_eq!(gen(A, "https://open.bigmodel.cn/api/anthropic"), "https://open.bigmodel.cn/api/anthropic/v1/messages");
        assert_eq!(gen(A, "https://api.moonshot.cn/anthropic/"), "https://api.moonshot.cn/anthropic/v1/messages");
        let models = resolve_url(&p(A, "https://api.anthropic.com"), Op::Models).unwrap();
        assert_eq!(models, "https://api.anthropic.com/v1/models");
    }

    #[test]
    fn gemini_join_and_model_guard() {
        use Protocol::GeminiNative as G;
        let want = "https://generativelanguage.googleapis.com/v1beta/models/m-1:generateContent";
        for base in [
            "https://generativelanguage.googleapis.com",
            "https://generativelanguage.googleapis.com/",
            "https://generativelanguage.googleapis.com/v1beta",
            "https://generativelanguage.googleapis.com/v1beta/openai",
            "https://generativelanguage.googleapis.com/v1beta/models/other:generateContent",
        ] {
            assert_eq!(gen(G, base), want, "base = {base}");
        }
        let mut prov = p(G, "https://generativelanguage.googleapis.com");
        prov.model = "models/gemini-x".into();
        assert!(resolve_url(&prov, Op::Generate).unwrap().ends_with("/models/gemini-x:generateContent"));
        // 模型名进路径：带 / ? 的一律拒绝，防止改写请求路径
        for bad in ["a/b", "a?b", "../x", ""] {
            prov.model = bad.into();
            assert!(resolve_url(&prov, Op::Generate).is_err(), "model = {bad}");
        }
    }

    #[test]
    fn full_url_is_verbatim_and_query_needs_it() {
        let mut prov = p(Protocol::OpenaiChat, "https://gw.example.com/custom/path?api-version=2024-10-21");
        assert!(resolve_url(&prov, Op::Generate).is_err());
        prov.full_url = true;
        assert_eq!(resolve_url(&prov, Op::Generate).unwrap(), "https://gw.example.com/custom/path?api-version=2024-10-21");
        assert!(resolve_url(&prov, Op::Models).is_err());
    }

    #[test]
    fn plain_http_only_for_local_hosts() {
        for ok in ["http://localhost:1234/v1", "http://127.0.0.1:11434", "http://192.168.1.20:8000/v1", "http://[::1]:8080"] {
            assert!(parse_endpoint(ok).is_ok(), "{ok}");
        }
        for bad in ["http://api.openai.com/v1", "http://8.8.8.8/v1", "ftp://x.com", "api.openai.com", ""] {
            assert!(parse_endpoint(bad).is_err(), "{bad}");
        }
    }

    #[test]
    fn auth_headers_per_protocol() {
        let h = auth_headers(&p(Protocol::OpenaiChat, "https://api.openai.com/v1")).unwrap();
        assert_eq!(h["authorization"], "Bearer sk-test");

        let h = auth_headers(&p(Protocol::GeminiNative, "https://generativelanguage.googleapis.com")).unwrap();
        assert_eq!(h["x-goog-api-key"], "sk-test");
        assert!(h.get("authorization").is_none());

        // 官方 Anthropic：只发 x-api-key；第三方兼容端点 auto 两个都发
        let h = auth_headers(&p(Protocol::Anthropic, "https://api.anthropic.com")).unwrap();
        assert_eq!(h["x-api-key"], "sk-test");
        assert_eq!(h["anthropic-version"], ANTHROPIC_VERSION);
        assert!(h.get("authorization").is_none());
        let h = auth_headers(&p(Protocol::Anthropic, "https://open.bigmodel.cn/api/anthropic")).unwrap();
        assert_eq!(h["x-api-key"], "sk-test");
        assert_eq!(h["authorization"], "Bearer sk-test");
        let mut prov = p(Protocol::Anthropic, "https://open.bigmodel.cn/api/anthropic");
        prov.auth_header = AuthHeader::Bearer;
        let h = auth_headers(&prov).unwrap();
        assert!(h.get("x-api-key").is_none());

        // 本地模型不填 Key：不发 Authorization
        let mut local = p(Protocol::OpenaiChat, "http://localhost:11434/v1");
        local.api_key = String::new();
        assert!(auth_headers(&local).unwrap().get("authorization").is_none());

        local.api_key = "sk-坏\n".into();
        assert!(auth_headers(&local).is_err());
    }

    const IMG: &str = "data:image/jpeg;base64,/9j/4AAQ";

    #[test]
    fn bodies_carry_image_in_each_protocol_shape() {
        let img = parse_image(IMG).unwrap();
        let b = build_body(&p(Protocol::OpenaiChat, "https://x.com"), "hi", Some(&img), 100, true);
        assert_eq!(b["messages"][0]["content"][1]["image_url"]["url"], IMG);
        assert_eq!(b["response_format"]["type"], "json_object");

        let b = build_body(&p(Protocol::OpenaiResponses, "https://x.com"), "hi", Some(&img), 100, true);
        assert_eq!(b["input"][0]["content"][0]["type"], "input_text");
        assert_eq!(b["input"][0]["content"][1]["image_url"], IMG);
        assert_eq!(b["text"]["format"]["type"], "json_object");

        let b = build_body(&p(Protocol::Anthropic, "https://x.com"), "hi", Some(&img), 100, true);
        assert_eq!(b["max_tokens"], 100);
        assert_eq!(b["messages"][0]["content"][0]["source"]["media_type"], "image/jpeg");
        assert_eq!(b["messages"][0]["content"][0]["source"]["data"], "/9j/4AAQ");
        assert_eq!(b["messages"][0]["content"][1]["text"], "hi");

        let b = build_body(&p(Protocol::GeminiNative, "https://x.com"), "hi", Some(&img), 100, true);
        assert_eq!(b["contents"][0]["parts"][1]["inline_data"]["mime_type"], "image/jpeg");
        assert_eq!(b["generationConfig"]["responseMimeType"], "application/json");
        assert!(b.get("model").is_none(), "Gemini 的模型在 URL 里，不进请求体");

        // 非 strict：可选参数全部去掉（400 重试用的那份）
        for proto in [Protocol::OpenaiChat, Protocol::OpenaiResponses, Protocol::Anthropic, Protocol::GeminiNative] {
            let b = build_body(&p(proto, "https://x.com"), "hi", None, 100, false);
            for k in ["temperature", "response_format", "text", "generationConfig"] {
                assert!(b.get(k).is_none(), "{proto:?} 非 strict 不该带 {k}");
            }
        }
    }

    #[test]
    fn image_data_url_validation() {
        assert!(parse_image("https://x.com/a.png").is_err());
        assert!(parse_image("data:text/plain;base64,aGk=").is_err());
        assert!(parse_image("data:image/png,raw").is_err());
        assert!(parse_image("data:image/png;base64,@@@").is_err());
    }

    #[test]
    fn extract_text_per_protocol() {
        let chat = json!({ "choices": [{ "message": { "content": " {\"a\":1} " } }] });
        assert_eq!(extract_text(Protocol::OpenaiChat, &chat).unwrap(), "{\"a\":1}");
        let chat_parts = json!({ "choices": [{ "message": { "content": [{ "type": "text", "text": "ab" }, { "type": "text", "text": "c" }] } }] });
        assert_eq!(extract_text(Protocol::OpenaiChat, &chat_parts).unwrap(), "abc");

        let resp = json!({ "output": [
            { "type": "reasoning", "summary": [] },
            { "type": "message", "content": [{ "type": "output_text", "text": "ok" }] },
        ] });
        assert_eq!(extract_text(Protocol::OpenaiResponses, &resp).unwrap(), "ok");
        assert_eq!(extract_text(Protocol::OpenaiResponses, &json!({ "output_text": "x" })).unwrap(), "x");

        let anth = json!({ "content": [{ "type": "thinking", "thinking": "..." }, { "type": "text", "text": "ok" }] });
        assert_eq!(extract_text(Protocol::Anthropic, &anth).unwrap(), "ok");

        let gem = json!({ "candidates": [{ "content": { "parts": [{ "text": "想", "thought": true }, { "text": "ok" }] } }] });
        assert_eq!(extract_text(Protocol::GeminiNative, &gem).unwrap(), "ok");

        assert!(extract_text(Protocol::OpenaiChat, &json!({ "choices": [] })).is_none());
        let blocked = json!({ "promptFeedback": { "blockReason": "SAFETY" } });
        assert!(empty_reply_hint(Protocol::GeminiNative, &blocked).contains("SAFETY"));
    }

    #[test]
    fn test_reply_requires_the_selected_protocol() {
        let replies = [
            (Protocol::OpenaiChat, json!({ "choices": [{ "message": { "content": " OK " } }] })),
            (Protocol::OpenaiResponses, json!({ "status": "completed", "error": null, "output": [
                { "type": "message", "content": [{ "type": "output_text", "text": "OK" }] },
            ] })),
            (Protocol::Anthropic, json!({ "type": "message", "content": [{ "type": "text", "text": "OK" }] })),
            (Protocol::GeminiNative, json!({ "candidates": [{ "content": { "parts": [{ "text": "OK" }] } }] })),
        ];
        for (protocol, body) in &replies {
            assert_eq!(test_reply(*protocol, body).unwrap(), "OK", "{protocol:?}");
            for (other, wrong_body) in &replies {
                if protocol != other {
                    assert!(test_reply(*protocol, wrong_body).is_err(), "{protocol:?} accepted {other:?}");
                }
            }
            for unrelated in [json!({ "status": "ok" }), json!({ "data": [{ "id": "model" }] }), json!([]), Value::Null] {
                assert!(test_reply(*protocol, &unrelated).is_err(), "{protocol:?}: {unrelated}");
            }
            let error_only = json!({ "error": { "message": "upstream unavailable" } });
            assert!(test_reply(*protocol, &error_only).unwrap_err().contains("upstream unavailable"));
            for error in [error_only["error"].clone(), json!("upstream unavailable")] {
                let mut with_error = body.clone();
                with_error["error"] = error;
                assert!(test_reply(*protocol, &with_error).unwrap_err().contains("upstream unavailable"));
            }
        }
    }

    #[test]
    fn test_reply_accepts_valid_responses_without_visible_text() {
        use Protocol::{Anthropic as A, GeminiNative as G, OpenaiChat as C, OpenaiResponses as R};
        for (protocol, body) in [
            (C, json!({ "choices": [{ "message": { "content": null, "reasoning_content": "thinking" } }] })),
            (C, json!({ "choices": [{ "message": { "reasoning": "thinking" } }] })),
            (R, json!({ "status": "incomplete", "incomplete_details": { "reason": "max_output_tokens" },
                "error": null, "output": [{ "type": "reasoning", "summary": [] }] })),
            (A, json!({ "type": "message", "stop_reason": "max_tokens", "content": [{ "type": "thinking", "thinking": "thinking" }] })),
            (A, json!({ "content": [{ "type": "redacted_thinking", "data": "opaque" }] })),
            (G, json!({ "candidates": [{ "content": { "parts": [{ "text": "thinking", "thought": true }] } }] })),
            (G, json!({ "candidates": [{ "finishReason": "MAX_TOKENS" }] })),
        ] {
            assert_eq!(test_reply(protocol, &body).unwrap(), "", "{protocol:?}: {body}");
        }
    }

    #[test]
    fn test_reply_rejects_malformed_protocol_shapes() {
        use Protocol::{Anthropic as A, GeminiNative as G, OpenaiChat as C, OpenaiResponses as R};
        for (protocol, body) in [
            (C, json!({ "choices": [] })),
            (C, json!({ "choices": [{ "delta": { "content": "OK" } }] })),
            (C, json!({ "choices": [{ "message": {} }] })),
            (C, json!({ "choices": [{ "message": { "content": 42 } }] })),
            (R, json!({ "output_text": "OK" })),
            (R, json!({ "output": [] })),
            (R, json!({ "output": [{ "type": "message", "content": [{ "type": "output_text", "text": 42 }] }] })),
            (A, json!({ "content": "OK" })),
            (A, json!({ "content": [{ "type": "text", "text": 42 }] })),
            (G, json!({ "candidates": [{ "content": { "parts": [{ "thought": true }] } }] })),
            (G, json!({ "candidates": [{ "content": { "parts": "OK" } }] })),
        ] {
            let err = test_reply(protocol, &body).unwrap_err();
            assert!(err.contains("所选协议"), "{protocol:?}: {body}: {err}");
        }
    }

    #[test]
    fn test_reply_rejects_unsuccessful_protocol_outcomes() {
        use Protocol::{Anthropic as A, GeminiNative as G, OpenaiChat as C, OpenaiResponses as R};
        for (protocol, body, reason) in [
            (C, json!({ "choices": [{ "finish_reason": "content_filter", "message": { "content": null } }] }), "content_filter"),
            (R, json!({ "status": "failed", "error": null, "output": [] }), "failed"),
            (R, json!({ "status": "cancelled", "output": [] }), "cancelled"),
            (R, json!({ "status": "in_progress", "output": [] }), "in_progress"),
            (R, json!({ "status": "incomplete", "incomplete_details": { "reason": "content_filter" }, "output": [] }), "content_filter"),
            (A, json!({ "type": "message", "stop_reason": "refusal", "content": [{ "type": "text", "text": "blocked" }] }), "refusal"),
            (G, json!({ "candidates": [{ "finishReason": "SAFETY", "content": { "parts": [{ "text": "partial" }] } }] }), "SAFETY"),
            (G, json!({ "promptFeedback": { "blockReason": "PROHIBITED_CONTENT" } }), "PROHIBITED_CONTENT"),
        ] {
            assert!(test_reply(protocol, &body).unwrap_err().contains(reason), "{protocol:?}: {body}");
        }
    }

    #[test]
    fn http_error_surfaces_server_message() {
        let e = http_error(401, br#"{"error":{"message":"Incorrect API key"}}"#);
        assert!(e.contains("401") && e.contains("API Key") && e.contains("Incorrect API key"), "{e}");
        let e = http_error(404, br#"{"message":"no route"}"#);
        assert!(e.contains("no route"), "{e}");
        let e = http_error(502, b"<html>bad gateway</html>");
        assert!(e.contains("502"), "{e}");
        assert!(http_error(500, &[b'x'; 5000]).chars().count() < 400);
    }

    #[test]
    fn parse_models_shapes() {
        let openai = json!({ "data": [{ "id": "b" }, { "id": "a" }] });
        assert_eq!(parse_models(Protocol::OpenaiChat, &openai), ["b", "a"]);
        let gem = json!({ "models": [
            { "name": "models/gemini-x", "supportedGenerationMethods": ["generateContent"] },
            { "name": "models/embed", "supportedGenerationMethods": ["embedContent"] },
        ] });
        assert_eq!(parse_models(Protocol::GeminiNative, &gem), ["gemini-x"]);
    }

    /// 本机起一个只回两次的假服务：第一次 400（模拟不认 `response_format` 的兼容端点），
    /// 第二次 200。验证真实发送链路：鉴权头真的发出去了、400 后去掉可选参数重发、
    /// 能从响应里取到文本。
    #[test]
    fn complete_retries_without_optional_params_on_400() {
        use std::io::{BufRead, BufReader, Read, Write};
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        let server = std::thread::spawn(move || {
            let mut seen = Vec::new();
            for status in ["400 Bad Request", "200 OK"] {
                let (mut sock, _) = listener.accept().unwrap();
                let mut reader = BufReader::new(sock.try_clone().unwrap());
                let (mut len, mut auth) = (0usize, String::new());
                loop {
                    let mut line = String::new();
                    reader.read_line(&mut line).unwrap();
                    if let Some((k, v)) = line.split_once(':') {
                        match k.to_ascii_lowercase().as_str() {
                            "content-length" => len = v.trim().parse().unwrap(),
                            "authorization" => auth = v.trim().to_string(),
                            _ => {}
                        }
                    }
                    if line == "\r\n" {
                        break;
                    }
                }
                let mut body = vec![0; len];
                reader.read_exact(&mut body).unwrap();
                seen.push((auth, String::from_utf8(body).unwrap()));
                let payload = if status.starts_with("200") {
                    r#"{"choices":[{"message":{"content":"{\"ok\":1}"}}]}"#
                } else {
                    r#"{"error":{"message":"response_format not supported"}}"#
                };
                write!(
                    sock,
                    "HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{payload}",
                    payload.len()
                )
                .unwrap();
            }
            seen
        });

        let prov = p(Protocol::OpenaiChat, &format!("http://127.0.0.1:{port}/v1"));
        let text = tauri::async_runtime::block_on(ai_complete(prov, "json please".into(), Some(IMG.into()))).unwrap();
        assert_eq!(text, "{\"ok\":1}");

        let seen = server.join().unwrap();
        assert_eq!(seen[0].0, "Bearer sk-test");
        assert!(seen[0].1.contains("response_format"), "第一次带可选参数");
        assert!(!seen[1].1.contains("response_format"), "400 后重发去掉可选参数");
        assert!(seen[1].1.contains(IMG), "重发仍带图");
    }

    #[test]
    fn resolve_preview_placeholder() {
        let mut prov = p(Protocol::GeminiNative, "https://generativelanguage.googleapis.com");
        prov.model = String::new();
        assert!(ai_resolve_url(prov).unwrap().ends_with("/v1beta/models/{模型}:generateContent"));
    }
}
