//! 窗口藏到托盘时，让 WebView2 真正进入后台态；重新显示时恢复。
//!
//! ## 为什么要单独做这一步
//!
//! tauri 的 `window.hide()` 只对外层 HWND 做 `ShowWindow(SW_HIDE)`
//! （tauri-runtime-wry 的 `WindowMessage::Hide` → tao `set_visible(false)`），
//! WebView2 控制器的 `IsVisible` 一直是 true。WebView2 不跟踪宿主窗口的显隐，
//! 微软的文档要求宿主在隐藏/最小化时自己调 `put_IsVisible(FALSE)` ——
//! 不调的话 Chromium 仍把页面当前台页：定时器不降频、合成器照常出帧。
//! 实测主窗藏到托盘后渲染进程仍占约 3% 单核、104 MB（前端早已停绘）。
//!
//! 所以隐藏时做两件事，显示时倒序撤回：
//! 1. `SetIsVisible(false)`：页面转后台，合成器停帧，定时器节流；
//! 2. `SetMemoryUsageTargetLevel(Low)`：让 Chromium 主动交出可换出的内存。
//!
//! **不要加 `TrySuspend`。** 它是异步的（回调里才报告结果），和「藏起来又马上打开」
//! 这类操作天然打架：`Resume()` 发出去时挂起还没落地，回调晚到一步把页面冻在挂起态，
//! 窗口看得见、内容却是死的 —— 实测从托盘唤出后 10 秒内页面冻结，且必现。
//! 内存的大头（GPU 进程）靠前两步就能降下来，见下。
//!
//! `ICoreWebView2_19`（内存目标）是较新运行时才有的接口；老运行时上 `cast` 失败
//! 就跳过那一步，不影响第 1 步。
//!
//! ## 为什么单独一个 crate
//!
//! webview2-com 的 COM 方法全是 `unsafe fn`，而 `netpeek-app` 写着
//! `unsafe_code = "forbid"`。与 uxtheme-shim 同一做法：口子只留在这一处。
//!
//! **只能在 UI 线程调用**（WebView2 是 STA 对象）。tauri 的 `with_webview`
//! 回调就在 UI 线程上。

#![deny(unsafe_op_in_unsafe_fn)]

use webview2_com::Microsoft::Web::WebView2::Win32::{
    ICoreWebView2Controller, ICoreWebView2_19, COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_LOW,
    COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_NORMAL,
};
use windows_core::Interface;

/// 把 WebView 切到前台（`active = true`）或后台（`false`）。
///
/// 只有 `IsVisible` 的失败会返回错误；内存目标是尽力而为，运行时不支持就静默跳过。
pub fn set_active(controller: &ICoreWebView2Controller, active: bool) -> windows_core::Result<()> {
    // SAFETY: 三个接口都来自 tauri 持有的、仍然存活的控制器；调用方保证在 UI 线程。
    unsafe {
        let webview = controller.CoreWebView2()?;
        if active {
            if let Ok(v19) = webview.cast::<ICoreWebView2_19>() {
                let _ = v19.SetMemoryUsageTargetLevel(COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_NORMAL);
            }
            controller.SetIsVisible(true)
        } else {
            controller.SetIsVisible(false)?;
            if let Ok(v19) = webview.cast::<ICoreWebView2_19>() {
                let _ = v19.SetMemoryUsageTargetLevel(COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_LOW);
            }
            Ok(())
        }
    }
}
