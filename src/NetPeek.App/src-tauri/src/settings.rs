// NetPeek 设置：settings.json 持久化 + 开机自启（注册表 HKCU\...\Run）。
//
// 设置项与默认值：
//   rateUnit        "auto" | "kb" | "mb" | "gb"  速率显示单位（auto 自适应）
//   retentionDays   天数，0 = 永久保留             历史保留期
//   autostart       是否登录时启动 UI             真实状态以注册表为准
//   recordUnattributed  是否记录未归因流量（预留，采集端尚未分表）
//   downAlertMb / upAlertMb  网速提醒阈值（MB/s），0 = 关闭；pipe.rs 每帧判断
//   countryDbPath   自定义 MMDB 路径，空 = 用内嵌的 DB-IP 国家库
//
// 开机自启直接用 reg.exe 读写（不引 windows 注册表 crate，
// 避免 windows-sys feature 组合的坑，见 docs/开发进度.md 第 5 节）。

use std::sync::Mutex;

use serde_json::json;
use tauri::{AppHandle, Manager};

const SETTINGS_FILE: &str = "settings.json";
const AUTOSTART_VALUE: &str = "NetPeek";

pub struct SettingsState {
    inner: Mutex<serde_json::Value>,
    // 写事务必须串行，但读阈值的采集线程不必等磁盘、MMDB 或 reg.exe。
    writer: Mutex<()>,
}

impl Default for SettingsState {
    fn default() -> Self {
        Self::new(defaults())
    }
}

impl SettingsState {
    fn new(value: serde_json::Value) -> Self {
        Self {
            inner: Mutex::new(value),
            writer: Mutex::new(()),
        }
    }

    fn snapshot(&self) -> serde_json::Value {
        self.inner.lock().unwrap_or_else(|e| e.into_inner()).clone()
    }

    fn update<T>(
        &self,
        edit: impl FnOnce(&serde_json::Value) -> Result<(serde_json::Value, T), String>,
    ) -> Result<T, String> {
        let _write = self.writer.lock().unwrap_or_else(|e| e.into_inner());
        let (next, result) = edit(&self.snapshot())?;
        *self.inner.lock().unwrap_or_else(|e| e.into_inner()) = next;
        Ok(result)
    }
}

/// 读取网速提醒阈值（downAlertMb, upAlertMb），缺省 / 非数值一律按 0（关闭）。
/// pipe.rs 每帧调用，锁内只取两个字段。
pub fn rate_alert_thresholds(state: &SettingsState) -> (f64, f64) {
    let v = state.inner.lock().unwrap_or_else(|e| e.into_inner());
    let num = |key: &str| {
        v.get(key)
            .and_then(|x| x.as_f64().or_else(|| x.as_i64().map(|i| i as f64)))
            .unwrap_or(0.0)
    };
    (num("downAlertMb"), num("upAlertMb"))
}

/// 读取历史保留期（天，0 = 永久保留）。
///
/// history 侧的 retention_days 是 prune 的唯一依据，而它此前只有一个硬编码的
/// 30 天初值 —— 只在用户当场改动那一刻才被 set_retention 推过去。于是选了
/// 「永久保留」的用户每次重启都会被按 30 天清一次，超期数据真的被删且不可恢复。
/// setup 阶段用这个函数把落盘的意图灌进去，见 lib.rs。
///
/// 取值已由 sanitize 夹在 [0, RETENTION_MAX_DAYS]；这里再兜一层，
/// 保证即便调用方绕过合并管线也不会把负数交给 prune（那会算出未来的 cutoff）。
pub fn retention_days(state: &SettingsState) -> i64 {
    state
        .inner
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .get("retentionDays")
        .and_then(|v| v.as_i64())
        .unwrap_or(30)
        .clamp(0, RETENTION_MAX_DAYS)
}

fn data_dir(app: &AppHandle) -> Result<std::path::PathBuf, String> {
    let dir = app
        .path()
        .app_data_dir()
        .map_err(|e| format!("无法定位应用数据目录: {e}"))?;
    std::fs::create_dir_all(&dir).map_err(|e| format!("创建数据目录失败: {e}"))?;
    Ok(dir)
}

fn defaults() -> serde_json::Value {
    json!({
        "rateUnit": "auto",
        "retentionDays": 30,
        "autostart": false,
        "recordUnattributed": true,
        "downAlertMb": 0,
        "upAlertMb": 0,
        "countryDbPath": "",
    })
}

/// 保留期上限（天）。0 = 永久保留是特殊语义，必须放行；3650 天（10 年）之后没有真实意义。
const RETENTION_MAX_DAYS: i64 = 3650;

/// 网速提醒阈值上限（MB/s）。远超任何真实链路，用途只是挡住误填的 1e9。
const ALERT_MAX_MB: f64 = 100_000.0;

/// 修正「能解析但离谱」的设置值。
///
/// 与 merged_with_defaults 的分工：那一步保证字段存在且类型大致对，这一步保证取值范围合理。
/// 缺了它，手工把 settings.json 改坏就会真的出事——retentionDays = -5 会让 prune 算出未来的
/// cutoff 从而清空全部历史；99999 则每次清理都做一次无意义的全表扫描。
///
/// 非法值一律「退回默认」而不是钳到边界：用户意图已经不可靠，猜不如给个安全值。
fn sanitize(v: &mut serde_json::Value) {
    let Some(obj) = v.as_object_mut() else { return };
    let d = defaults();

    // rateUnit：白名单。前端 select 只认这四个，其他取值（含拼写错误）退回 auto。
    let unit_ok = obj
        .get("rateUnit")
        .and_then(|x| x.as_str())
        .is_some_and(|s| matches!(s, "auto" | "kb" | "mb" | "gb"));
    if !unit_ok {
        obj.insert("rateUnit".into(), d["rateUnit"].clone());
    }

    // retentionDays：整数且落在 [0, 3650]。
    let days_ok = obj
        .get("retentionDays")
        .and_then(|x| x.as_i64())
        .is_some_and(|n| (0..=RETENTION_MAX_DAYS).contains(&n));
    if !days_ok {
        obj.insert("retentionDays".into(), d["retentionDays"].clone());
    }

    // 提醒阈值：非有限值（NaN/Infinity）、负数、超上限都归零（= 关闭）。
    // 这里是「宁可少提醒，不可每帧狂弹」。
    for key in ["downAlertMb", "upAlertMb"] {
        let ok = obj
            .get(key)
            .and_then(|x| x.as_f64())
            .is_some_and(|n| n.is_finite() && (0.0..=ALERT_MAX_MB).contains(&n));
        if !ok {
            obj.insert(key.into(), serde_json::json!(0));
        }
    }

    // 布尔项：JSON 里写成 "true" / 1 都算非法，退回默认。
    for key in ["autostart", "recordUnattributed"] {
        if !obj.get(key).is_some_and(serde_json::Value::is_boolean) {
            obj.insert(key.into(), d[key].clone());
        }
    }

    // 自定义国家库路径：只保证是字符串。**不在这里判文件存不存在**——路径可能指向
    // 还没插上的移动硬盘，那种情况该由 geo::apply 报错并保留原库，
    // 而不是把用户的设置悄悄改成空串（他下次插上盘还得重填）。
    if !obj
        .get("countryDbPath")
        .is_some_and(serde_json::Value::is_string)
    {
        obj.insert("countryDbPath".into(), d["countryDbPath"].clone());
    }
}

/// 按设置内容切换国家库。失败只回错误串，不动全局状态（见 geo::apply 的说明）。
fn apply_country_db(value: &serde_json::Value) -> Result<crate::geo::DbInfo, String> {
    crate::geo::apply(value.get("countryDbPath").and_then(|v| v.as_str()))
}

/// 读 settings.json（不存在返回 None，交给上层补默认值）。
///
/// 文件存在但解析失败时，先备份到 `settings.json.corrupt-<时间戳>` 再返回 None：否则
/// 整份设置静默退默认，retentionDays 从「永久保留」(0) 变回 30，接着 prune 删掉超 30 天
/// 的历史。备份留了现场，下次 save 写的是全新文件。
fn read_settings_file(path: &std::path::Path) -> Option<serde_json::Value> {
    let bytes = std::fs::read(path).ok()?;
    match decode_settings_bytes(&bytes).and_then(|text| parse_settings(&text)) {
        Some(v) => Some(v),
        None => {
            backup_corrupt_settings(path);
            None
        }
    }
}

/// 把损坏的设置文件挪走，保留现场供人工找回（与 theme.rs 同套策略）。
fn backup_corrupt_settings(path: &std::path::Path) {
    let stamp = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs())
        .unwrap_or(0);
    let backup = path.with_file_name(format!("{SETTINGS_FILE}.corrupt-{stamp}"));
    if let Err(e) = std::fs::rename(path, &backup) {
        eprintln!("[NetPeek] 设置文件损坏，备份失败（保留原文件）: {e}");
    } else {
        eprintln!(
            "[NetPeek] 设置文件无法解析，已备份到 {}，回退默认值",
            backup.display()
        );
    }
}

/// 设置文件解码。Windows 上「手工编辑 JSON」自带一串编码坑：
/// 记事本默认写 UTF-8 **带 BOM**，PowerShell 5.1 的 `-Encoding utf8` 也加 BOM，
/// 「另存为 Unicode」则是 UTF-16LE/BE。
///
/// 而 serde_json 不认 BOM —— 它把 `EF BB BF` 当成非法首字符，
/// 报 "expected value at line 1 column 1"。原来的写法是 `.ok()?` 一路吞掉，
/// 结果是**整份设置静默退回默认值**：用户改完 rateUnit / 保留期 / 提醒阈值，
/// 重启发现全白改了，还没有任何提示。（真机实测复现，见 docs/开发进度.md §19.1）
///
/// 非 UTF-8 的二进制内容由 `from_utf8` 拦下，落在同一个 None 分支。
fn decode_settings_bytes(bytes: &[u8]) -> Option<String> {
    match bytes {
        [0xEF, 0xBB, 0xBF, rest @ ..] => String::from_utf8(rest.to_vec()).ok(),
        [0xFF, 0xFE, rest @ ..] => utf16_to_string(rest, true),
        [0xFE, 0xFF, rest @ ..] => utf16_to_string(rest, false),
        _ => String::from_utf8(bytes.to_vec()).ok(),
    }
}

/// UTF-16 字节转字符串。奇数字节直接判失败（截断的文件不该当成「几乎正确」）。
fn utf16_to_string(bytes: &[u8], little_endian: bool) -> Option<String> {
    let mut units = Vec::with_capacity(bytes.len() / 2);
    for pair in bytes.chunks_exact(2) {
        units.push(if little_endian {
            u16::from_le_bytes([pair[0], pair[1]])
        } else {
            u16::from_be_bytes([pair[0], pair[1]])
        });
    }
    if bytes.len() % 2 != 0 {
        return None;
    }
    String::from_utf16(&units).ok()
}

/// 解析设置文本。除 BOM 之外的空白照旧交给 serde_json（它本来就允许前导空白）。
fn parse_settings(text: &str) -> Option<serde_json::Value> {
    serde_json::from_str(text.trim_start_matches('\u{feff}')).ok()
}

/// 文件内容并入默认值：缺字段补默认、未知字段原样保留（向后兼容旧版本多出的项）。
/// init 与 load_settings 共用 —— 合并规则只此一份，两处各写一遍迟早漂移。
fn merged_with_defaults(file: Option<serde_json::Value>) -> serde_json::Value {
    let mut out = defaults();
    let Some(v) = file else { return out };
    let (Some(src), Some(dst)) = (v.as_object(), out.as_object_mut()) else {
        return out;
    };
    for (k, dv) in defaults().as_object().unwrap() {
        dst.entry(k.clone()).or_insert(dv.clone());
    }
    for (k, vv) in src {
        dst.insert(k.clone(), vv.clone());
    }
    // 补默认值之后再做范围修正；保存补丁时也沿用相同的 sanitize 规则。
    sanitize(&mut out);
    out
}

/// 启动时加载 settings.json 到内存（缺字段补默认值），返回就绪状态供 app.manage()。
pub fn init(app: &AppHandle) -> Result<SettingsState, String> {
    let path = data_dir(app)?.join(SETTINGS_FILE);
    let inner = merged_with_defaults(read_settings_file(&path));
    // 内嵌国家库是默认；配了外部库就在这里换掉。失败不影响启动——
    // 国家解析退回内嵌库，设置屏会显示实际生效的是哪一个。
    if let Err(e) = apply_country_db(&inner) {
        eprintln!("[NetPeek] 自定义国家库加载失败，改用内嵌库：{e}");
    }
    Ok(SettingsState::new(inner))
}

/// 读取设置（内存态 JSON 字符串）。
#[tauri::command]
pub fn load_settings(app: AppHandle) -> Result<String, String> {
    // 窗口页面可能在 setup 完成前就 invoke（如 visible 的窗口提前加载），
    // 此时 state 尚未 manage：回退到文件/默认值，不 panic。
    let inner = match app.try_state::<SettingsState>() {
        Some(state) => state.snapshot(),
        None => {
            let path = data_dir(&app)?.join(SETTINGS_FILE);
            merged_with_defaults(read_settings_file(&path))
        }
    };
    serde_json::to_string(&inner).map_err(|e| format!("设置序列化失败: {e}"))
}

/// 保存普通设置。只有显式传入布尔型 autostart 才同步注册表；国家库只由换库命令维护。
#[tauri::command]
pub async fn save_settings(app: AppHandle, json: String) -> Result<(), String> {
    let patch = serde_json::from_str(&json).map_err(|e| format!("设置 JSON 解析失败: {e}"))?;
    tauri::async_runtime::spawn_blocking(move || save_settings_blocking(&app, patch))
        .await
        .map_err(|e| format!("保存设置任务失败: {e}"))?
}

fn save_settings_blocking(app: &AppHandle, patch: serde_json::Value) -> Result<(), String> {
    let state = app
        .try_state::<SettingsState>()
        .ok_or("设置尚未初始化，请稍后重试")?;
    let path = data_dir(app)?.join(SETTINGS_FILE);
    state.update(|current| {
        save_settings_update(
            current,
            &patch,
            |value| persist_settings(&path, value),
            get_autostart_impl,
            set_autostart_impl,
        )
    })
}

fn save_settings_update(
    current: &serde_json::Value,
    patch: &serde_json::Value,
    persist: impl FnOnce(&serde_json::Value) -> Result<(), String>,
    read_autostart: impl FnOnce() -> Result<bool, String>,
    write_autostart: impl FnOnce(bool) -> Result<(), String>,
) -> Result<(serde_json::Value, ()), String> {
    let patch = patch.as_object().ok_or("设置 JSON 必须是对象")?;
    let mut next = current.clone();
    for (k, v) in patch {
        if !matches!(k.as_str(), "countryDbPath" | "autostart") {
            next[k.as_str()] = v.clone();
        }
    }
    sanitize(&mut next);
    if let Some(want) = patch.get("autostart").and_then(serde_json::Value::as_bool) {
        // 缓存可落后于注册表。只比较真实值，失败不发布请求值，下一次仍可重试。
        if read_autostart()? != want {
            write_autostart(want)?;
        }
        next["autostart"] = json!(want);
    }
    persist(&next)?;
    Ok((next, ()))
}

fn persist_settings(path: &std::path::Path, value: &serde_json::Value) -> Result<(), String> {
    let pretty = serde_json::to_vec_pretty(value).map_err(|e| format!("设置序列化失败: {e}"))?;
    crate::write_atomic(path, &pretty).map_err(|e| format!("保存设置失败: {e}"))
}

/// 当前生效的国家库描述（JSON）：模式、路径、库类型、构建日期、节点数。
#[tauri::command]
pub fn country_db_info() -> String {
    serde_json::to_string(&crate::geo::info()).unwrap_or_else(|_| "{}".into())
}

/// 指定自定义国家库路径（空串 = 用回内嵌库）。
#[tauri::command]
pub async fn set_country_db(app: AppHandle, path: String) -> Result<String, String> {
    tauri::async_runtime::spawn_blocking(move || set_country_db_blocking(&app, &path))
        .await
        .map_err(|e| format!("切换国家库任务失败：{e}"))?
}

fn set_country_db_blocking(app: &AppHandle, path: &str) -> Result<String, String> {
    let state = app
        .try_state::<SettingsState>()
        .ok_or("设置尚未初始化，请稍后重试")?;
    let settings_path = data_dir(app)?.join(SETTINGS_FILE);
    let trimmed = path.trim();
    let info = state.update(|current| {
        if !trimmed.is_empty() {
            crate::geo::probe(std::path::Path::new(trimmed))?;
        }
        switch_country_db(
            current,
            trimmed,
            |value| persist_settings(&settings_path, value),
            apply_country_db,
        )
    })?;
    serde_json::to_string(&info).map_err(|e| format!("国家库状态序列化失败：{e}"))
}

fn switch_country_db<T>(
    current: &serde_json::Value,
    path: &str,
    persist: impl Fn(&serde_json::Value) -> Result<(), String>,
    apply: impl FnOnce(&serde_json::Value) -> Result<T, String>,
) -> Result<(serde_json::Value, T), String> {
    let mut next = current.clone();
    next["countryDbPath"] = json!(path);
    persist(&next)?;
    // 若文件在 probe 后消失或损坏，apply 会保留正在用的库，也恢复原配置。
    match apply(&next) {
        Ok(info) => Ok((next, info)),
        Err(e) => match persist(current) {
            Ok(()) => Err(e),
            Err(rollback) => Err(format!("{e}；恢复原国家库配置失败：{rollback}")),
        },
    }
}

/// 弹出系统文件选择框挑一个 MMDB，选中即生效（取消返回空串，调用方无动作）。
#[tauri::command]
pub async fn pick_country_db(app: AppHandle) -> Result<String, String> {
    use tauri_plugin_dialog::DialogExt;

    // spawn_blocking 要拿走所有权，而 app 后面还要用来落盘，所以克隆一份进去。
    let for_dialog = app.clone();
    let picked = tauri::async_runtime::spawn_blocking(move || {
        for_dialog
            .dialog()
            .file()
            .add_filter("MaxMind 数据库", &["mmdb"])
            .set_title("选择国家/地区数据库（.mmdb）")
            .blocking_pick_file()
    })
    .await
    .map_err(|e| format!("打开文件选择框失败：{e}"))?;

    let Some(p) = picked else {
        return Ok("".into());
    };
    set_country_db(app, p.to_string()).await
}

/// 应用数据目录的绝对路径。设置屏「关于」列展示它，用户要找日志和 history.db 时有个去处。
#[tauri::command]
pub fn data_dir_path(app: AppHandle) -> Result<String, String> {
    Ok(data_dir(&app)?.to_string_lossy().to_string())
}

/// 采集服务日志的绝对路径（%ProgramData%\NetPeek\collector.log）。
/// 服务以 LocalSystem 身份运行，界面拿不到它的标准输出；ETW 会话启动失败、
/// 采集主循环异常、进程崩溃堆栈都只落在这个文件里——它是排查「界面永远离线」的唯一入口。
fn collector_log_file() -> std::path::PathBuf {
    let base = std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".into());
    std::path::Path::new(&base)
        .join("NetPeek")
        .join("collector.log")
}

/// 日志路径（设置屏展示用，此时文件可能尚未生成）。
#[tauri::command]
pub fn collector_log_path() -> String {
    collector_log_file().to_string_lossy().to_string()
}

/// 在资源管理器中定位采集服务日志。
#[tauri::command]
pub fn open_collector_log() -> Result<String, String> {
    let path = collector_log_file();
    if !path.exists() {
        return Err("采集日志尚未生成：采集服务还没启动过，或 %ProgramData% 不可写".into());
    }
    // /select 直接把文件高亮出来，比单开目录少一步点击。
    std::process::Command::new("explorer")
        .arg(format!("/select,{}", path.display()))
        .spawn()
        .map_err(|e| format!("打开资源管理器失败：{e}"))?;
    Ok(path.to_string_lossy().to_string())
}

/// 读取注册表确认开机自启真实状态（settings.json 可能过时）。
///
/// async + spawn_blocking：`reg query` 要等子进程退出（几十毫秒），而本命令在设置屏
/// 打开时被调用；留在同步命令里会占住主线程，窗口当场冻住。async 命令本身跑在 tokio
/// 工作线程上，但里面直接调 `.output()` 一样是阻塞 —— 必须再套一层 spawn_blocking。
#[tauri::command]
pub async fn get_autostart() -> Result<bool, String> {
    tauri::async_runtime::spawn_blocking(get_autostart_impl)
        .await
        .map_err(|e| format!("读取开机自启任务失败: {e}"))?
}

fn get_autostart_impl() -> Result<bool, String> {
    let out = std::process::Command::new("reg")
        .args([
            "query",
            r"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
            "/v",
            AUTOSTART_VALUE,
        ])
        .output()
        .map_err(|e| format!("读取开机自启失败: {e}"))?;
    Ok(out.status.success())
}

/// 设置/取消开机自启：与保存命令共用比较、持久化和写锁。
#[tauri::command]
pub async fn set_autostart(app: AppHandle, enabled: bool) -> Result<(), String> {
    tauri::async_runtime::spawn_blocking(move || {
        save_settings_blocking(&app, json!({"autostart": enabled}))
    })
    .await
    .map_err(|e| format!("设置开机自启任务失败: {e}"))?
}

fn set_autostart_impl(enabled: bool) -> Result<(), String> {
    let out = if enabled {
        let exe = std::env::current_exe().map_err(|e| format!("定位程序路径失败: {e}"))?;
        // 路径必须带引号存进 Run 键：安装目录常含空格（C:\Program Files\...），
        // Windows 用 CreateProcess 启动未加引号的 Run 项时会按空格逐段试探
        //（先试 C:\Program.exe 再试完整路径），轻则启动失败，重则被同目录下
        // 抢跑的 Program.exe 劫持。存成带引号的 REG_SZ 消除歧义。
        let quoted = format!("\"{}\"", exe.to_string_lossy());
        std::process::Command::new("reg")
            .args([
                "add",
                r"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
                "/v",
                AUTOSTART_VALUE,
                "/t",
                "REG_SZ",
                "/d",
                &quoted,
                "/f",
            ])
            .output()
    } else {
        std::process::Command::new("reg")
            .args([
                "delete",
                r"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
                "/v",
                AUTOSTART_VALUE,
                "/f",
            ])
            .output()
    };
    let action = if enabled { "设置" } else { "取消" };
    let out = out.map_err(|e| format!("{action}开机自启失败: {e}"))?;
    if !out.status.success() {
        return Err(format!(
            "{action}开机自启失败: {}",
            String::from_utf8_lossy(&out.stderr).trim()
        ));
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    /// 走完整的「合并 + 修正」管线，和 init / save_settings 路径一致。
    fn merged(file: serde_json::Value) -> serde_json::Value {
        merged_with_defaults(Some(file))
    }

    #[test]
    fn retention_days_out_of_range_falls_back_to_default() {
        // -5 会让 prune 算出未来的 cutoff 从而清空历史；99999 只是无意义的全表扫描。
        assert_eq!(
            merged(json!({ "retentionDays": -5 }))["retentionDays"].as_i64(),
            Some(30)
        );
        assert_eq!(
            merged(json!({ "retentionDays": 99999 }))["retentionDays"].as_i64(),
            Some(30)
        );
        // 类型不对（字符串）同样退回默认。
        assert_eq!(
            merged(json!({ "retentionDays": "30" }))["retentionDays"].as_i64(),
            Some(30)
        );
    }

    #[test]
    fn retention_days_boundaries_are_accepted() {
        // 0 = 永久保留，是合法值，不能被当成 falsy 修掉。
        assert_eq!(
            merged(json!({ "retentionDays": 0 }))["retentionDays"].as_i64(),
            Some(0)
        );
        assert_eq!(
            merged(json!({ "retentionDays": 365 }))["retentionDays"].as_i64(),
            Some(365)
        );
        assert_eq!(
            merged(json!({ "retentionDays": RETENTION_MAX_DAYS }))["retentionDays"].as_i64(),
            Some(RETENTION_MAX_DAYS)
        );
    }

    #[test]
    fn rate_unit_whitelist() {
        assert_eq!(
            merged(json!({ "rateUnit": "tb" }))["rateUnit"].as_str(),
            Some("auto")
        );
        // 大小写敏感："MB" 不是白名单成员，退回 auto。
        assert_eq!(
            merged(json!({ "rateUnit": "MB" }))["rateUnit"].as_str(),
            Some("auto")
        );
        assert_eq!(
            merged(json!({ "rateUnit": "gb" }))["rateUnit"].as_str(),
            Some("gb")
        );
    }

    #[test]
    fn alert_thresholds_non_finite_and_negative_go_to_zero() {
        assert_eq!(
            merged(json!({ "downAlertMb": -1 }))["downAlertMb"].as_f64(),
            Some(0.0)
        );
        assert_eq!(
            merged(json!({ "upAlertMb": 1e9 }))["upAlertMb"].as_f64(),
            Some(0.0)
        );
        assert_eq!(
            merged(json!({ "upAlertMb": ALERT_MAX_MB + 1.0 }))["upAlertMb"].as_f64(),
            Some(0.0)
        );
        // 正常值原样保留。
        assert_eq!(
            merged(json!({ "downAlertMb": 12.5 }))["downAlertMb"].as_f64(),
            Some(12.5)
        );
    }

    #[test]
    fn booleans_with_wrong_type_fall_back_to_default() {
        assert_eq!(
            merged(json!({ "autostart": "true" }))["autostart"].as_bool(),
            Some(false)
        );
        assert_eq!(
            merged(json!({ "recordUnattributed": 1 }))["recordUnattributed"].as_bool(),
            Some(true)
        );
        assert_eq!(
            merged(json!({ "autostart": true }))["autostart"].as_bool(),
            Some(true)
        );
    }

    #[test]
    fn unknown_fields_survive_sanitize() {
        // 向后兼容：旧版本多出来的字段不能因为修正流程被吃掉。
        assert_eq!(
            merged(json!({ "futureFlag": 7 }))["futureFlag"].as_i64(),
            Some(7)
        );
        // 缺字段时补齐默认值。
        assert_eq!(merged(json!({}))["rateUnit"].as_str(), Some("auto"));
    }

    #[test]
    fn country_db_path_is_string_or_default() {
        assert_eq!(
            merged(json!({ "countryDbPath": 7 }))["countryDbPath"].as_str(),
            Some("")
        );
        assert_eq!(
            merged(json!({ "countryDbPath": null }))["countryDbPath"].as_str(),
            Some("")
        );
        assert_eq!(
            merged(json!({ "countryDbPath": "D:\\geo\\GeoLite2-Country.mmdb" }))["countryDbPath"]
                .as_str(),
            Some("D:\\geo\\GeoLite2-Country.mmdb")
        );
        // 不存在的路径要原样保留：可能只是移动硬盘还没插上，
        // 悄悄清空会让用户下次插上盘还得重填一遍。
        assert_eq!(
            merged(json!({ "countryDbPath": "Z:\\暂时没有\\x.mmdb" }))["countryDbPath"].as_str(),
            Some("Z:\\暂时没有\\x.mmdb")
        );
    }

    #[test]
    fn normal_save_preserves_latest_country_db_and_skips_autostart() {
        let state = SettingsState::new(merged(json!({
            "countryDbPath": "latest.mmdb", "autostart": true, "futureFlag": 7
        })));
        for patch in [
            json!({"rateUnit": "mb", "countryDbPath": "stale.mmdb"}),
            json!({"rateUnit": "mb", "countryDbPath": "", "autostart": "false"}),
            json!({"rateUnit": "mb"}),
        ] {
            state
                .update(|current| {
                    save_settings_update(
                        current,
                        &patch,
                        |value| {
                            assert_eq!(value["countryDbPath"], "latest.mmdb");
                            assert_eq!(value["autostart"], true);
                            assert_eq!(value["futureFlag"], 7);
                            assert_eq!(value["rateUnit"], "mb");
                            Ok(())
                        },
                        || panic!("普通保存不应读注册表"),
                        |_| panic!("普通保存不应写注册表"),
                    )
                })
                .unwrap();
        }
        assert_eq!(state.snapshot()["countryDbPath"], "latest.mmdb");
    }

    #[test]
    fn autostart_compares_actual_state_and_retries_failed_write() {
        use std::cell::Cell;

        for want in [false, true] {
            // 文件缓存已经等于请求值，注册表却不同；仍得写，两种翻转都要能重试。
            let state = SettingsState::new(merged(json!({"autostart": want})));
            let actual = Cell::new(!want);
            let patch = json!({"autostart": want, "rateUnit": "gb"});
            assert!(state
                .update(|current| save_settings_update(
                    current,
                    &patch,
                    |_| panic!("注册表写入失败不应发布新配置"),
                    || Ok(actual.get()),
                    |enabled| {
                        assert_eq!(enabled, want);
                        Err("注册表写失败".into())
                    },
                ))
                .is_err());
            assert_eq!(state.snapshot()["rateUnit"], "auto");

            state
                .update(|current| {
                    save_settings_update(
                        current,
                        &patch,
                        |next| {
                            assert_eq!(next["autostart"], want);
                            assert_eq!(actual.get(), want, "先同步注册表，再持久化配置");
                            Ok(())
                        },
                        || Ok(actual.get()),
                        |enabled| {
                            actual.set(enabled);
                            Ok(())
                        },
                    )
                })
                .unwrap();
            assert_eq!(state.snapshot()["rateUnit"], "gb");

            let stale = merged(json!({"autostart": !want}));
            let (next, ()) = save_settings_update(
                &stale,
                &patch,
                |_| Ok(()),
                || Ok(actual.get()),
                |_| panic!("实际状态已经正确，无须再写注册表"),
            )
            .unwrap();
            assert_eq!(next["autostart"], want);
        }
    }

    #[test]
    fn failed_country_switch_preserves_previous_state() {
        use std::cell::RefCell;

        let state = SettingsState::new(merged(json!({"countryDbPath": "previous.mmdb"})));
        let disk = RefCell::new(state.snapshot());
        let result = state.update(|current| {
            switch_country_db(
                current,
                "new.mmdb",
                |_| Err("磁盘不可写".into()),
                |_| -> Result<(), String> { panic!("保存失败不能切换实际使用的库") },
            )
        });
        assert!(result.is_err());
        let result = state.update(|current| {
            switch_country_db(
                current,
                "new.mmdb",
                |value| {
                    *disk.borrow_mut() = value.clone();
                    Ok(())
                },
                |_| {
                    assert_eq!(disk.borrow()["countryDbPath"], "new.mmdb");
                    Err::<(), _>("库文件在校验后被移除".into())
                },
            )
        });
        assert!(result.is_err());
        assert_eq!(disk.borrow()["countryDbPath"], "previous.mmdb");
        assert_eq!(*disk.borrow(), state.snapshot());
    }

    #[test]
    fn ordinary_save_and_country_switch_merge_under_same_writer_lock() {
        use std::sync::mpsc;

        for country_first in [true, false] {
            let state = SettingsState::new(merged(json!({"countryDbPath": "old.mmdb"})));
            let disk = Mutex::new(state.snapshot());
            let (entered_tx, entered_rx) = mpsc::channel();
            let (release_tx, release_rx) = mpsc::channel();
            let release_rx = Mutex::new(release_rx);
            let update = |country, first| {
                state
                    .update(|current| {
                        let persist = |value: &serde_json::Value| {
                            if first {
                                entered_tx.send(()).unwrap();
                                release_rx.lock().unwrap().recv().unwrap();
                            }
                            *disk.lock().unwrap() = value.clone();
                            Ok(())
                        };
                        if country {
                            switch_country_db(current, "new.mmdb", persist, |_| Ok(()))
                        } else {
                            save_settings_update(
                                current,
                                &json!({"rateUnit": "mb", "countryDbPath": "old.mmdb"}),
                                persist,
                                || panic!("普通保存不应读注册表"),
                                |_| panic!("普通保存不应写注册表"),
                            )
                        }
                    })
                    .unwrap();
            };
            std::thread::scope(|scope| {
                scope.spawn(|| update(country_first, true));
                entered_rx.recv().unwrap();
                let held = state.writer.try_lock().is_err();
                scope.spawn(|| update(!country_first, false));
                release_tx.send(()).unwrap();
                assert!(held, "持久化期间写事务仍须持锁");
            });
            let final_value = state.snapshot();
            assert_eq!(final_value["countryDbPath"], "new.mmdb");
            assert_eq!(final_value["rateUnit"], "mb");
            assert_eq!(*disk.lock().unwrap(), final_value);
        }
    }

    #[test]
    fn collector_log_path_matches_collector_side() {
        // 采集端（C#）写的是 %ProgramData%\NetPeek\collector.log，
        // 这里必须拼出同一个位置，否则「查看日志」会指向一个永远不存在的文件。
        let text = collector_log_file().to_string_lossy().to_string();
        assert!(text.ends_with("collector.log"), "实际路径：{text}");
        assert!(text.contains("NetPeek"), "实际路径：{text}");
    }

    // ---- 设置文件编码（真机实测踩到的坑，见 §19.1）----

    #[test]
    fn utf8_bom_is_stripped() {
        let body = r#"{"retentionDays": 7, "rateUnit": "gb"}"#;
        let mut bytes = vec![0xEF, 0xBB, 0xBF];
        bytes.extend_from_slice(body.as_bytes());
        let text = decode_settings_bytes(&bytes).expect("带 BOM 的 UTF-8 应当能解码");
        assert_eq!(text, body);
        // 关键一步：解码后的文本要能真的被 serde_json 吃下。
        // 只断言「解出了字符串」是不够的——原来的写法就是能读出字符串、
        // 但 from_str 直接失败，于是整份设置静默退回默认值。
        assert_eq!(parse_settings(&text).unwrap()["retentionDays"], 7);
    }

    #[test]
    fn bom_free_utf8_still_works() {
        let text = decode_settings_bytes(br#"{"rateUnit":"mb"}"#).unwrap();
        assert_eq!(parse_settings(&text).unwrap()["rateUnit"], "mb");
        // 中文路径也要能过（BOM 剥离不能顺手按字节切片切坏多字节字符）。
        // 注意用 `"..."` + as_bytes()：`br#"..."#` 只接受 ASCII，写不进中文。
        let cjk = r#"{"countryDbPath":"D:\\国家库\\x.mmdb"}"#;
        let text = decode_settings_bytes(cjk.as_bytes()).unwrap();
        assert_eq!(
            parse_settings(&text).unwrap()["countryDbPath"],
            "D:\\国家库\\x.mmdb"
        );
    }

    #[test]
    fn utf16_settings_are_decoded() {
        let body = r#"{"retentionDays": 90}"#;
        // UTF-16LE（记事本「另存为 Unicode」）
        let mut le = vec![0xFF, 0xFE];
        for u in body.encode_utf16() {
            le.extend_from_slice(&u.to_le_bytes());
        }
        let text = decode_settings_bytes(&le).expect("UTF-16LE 应当能解码");
        assert_eq!(parse_settings(&text).unwrap()["retentionDays"], 90);

        // UTF-16BE（带 BOM，少见但要认）
        let mut be = vec![0xFE, 0xFF];
        for u in body.encode_utf16() {
            be.extend_from_slice(&u.to_be_bytes());
        }
        let text = decode_settings_bytes(&be).expect("UTF-16BE 应当能解码");
        assert_eq!(parse_settings(&text).unwrap()["retentionDays"], 90);
    }

    #[test]
    fn broken_encodings_fall_through_to_none() {
        // 非法 UTF-8（0xFF 单独出现）既不是 BOM 也不是合法序列，必须失败而不是乱码通过。
        assert!(decode_settings_bytes(&[0xFF, 0x00, 0x41]).is_none());
        // 截断的 UTF-16：奇数字节直接判失败，不当成「差不多能用」。
        assert!(decode_settings_bytes(&[0xFF, 0xFE, 0x7B, 0x00, 0x41]).is_none());
        // 空文件不是合法 JSON，落到 None 由上层补默认值。
        assert!(parse_settings("").is_none());
        assert!(parse_settings("\u{feff}").is_none());
    }

    #[test]
    fn bom_file_end_to_end_keeps_user_values() {
        // 端到端：带 BOM 的文件内容走完整「解码 → 解析 → 补默认 → 修正」管线，
        // 用户改过的值必须活下来。这是真机上丢掉设置的那条路径。
        let body =
            r#"{"retentionDays": 7, "rateUnit": "gb", "downAlertMb": 1.5, "upAlertMb": 2.5}"#;
        let mut bytes = vec![0xEF, 0xBB, 0xBF];
        bytes.extend_from_slice(body.as_bytes());
        let text = decode_settings_bytes(&bytes).unwrap();
        let out = merged_with_defaults(parse_settings(&text));
        assert_eq!(out["retentionDays"], 7, "保留期被 BOM 吃掉了");
        assert_eq!(out["rateUnit"], "gb", "速率单位被 BOM 吃掉了");
        assert_eq!(out["downAlertMb"], 1.5);
        assert_eq!(out["upAlertMb"], 2.5);
        // 缺的字段照旧补默认值。
        assert_eq!(out["autostart"], false);
    }
}
