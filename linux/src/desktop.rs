use crate::platform::Sensitive;
use crate::system::CommandSpec;

pub const CLIPBOARD_CLEAR_SECS: u64 = 60;
pub const NOTIFICATION_COOLDOWN_MS: u64 = 10_000;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ClipboardBackend {
    WlCopy,
    Xclip,
    Xsel,
    None,
}

/// Chooses Wayland (`wl-copy`) or X11 (`xclip` / `xsel`) based on environment and available tools.
pub fn select_clipboard_backend(
    wayland_display: Option<&str>,
    x11_display: Option<&str>,
    has_wl_copy: bool,
    has_xclip: bool,
    has_xsel: bool,
) -> ClipboardBackend {
    if wayland_display.is_some_and(|v| !v.is_empty()) && has_wl_copy {
        return ClipboardBackend::WlCopy;
    }
    if x11_display.is_some_and(|v| !v.is_empty()) {
        if has_xclip {
            return ClipboardBackend::Xclip;
        }
        if has_xsel {
            return ClipboardBackend::Xsel;
        }
    }
    ClipboardBackend::None
}

/// Builds a secret-safe clipboard copy command (secret passed via stdin, NEVER in argv).
pub fn build_clipboard_copy_spec(
    backend: ClipboardBackend,
    secret: &Sensitive,
) -> Option<CommandSpec> {
    let (program, args) = match backend {
        ClipboardBackend::WlCopy => ("wl-copy", vec!["--type", "text/plain;charset=utf-8"]),
        ClipboardBackend::Xclip => ("xclip", vec!["-selection", "clipboard", "-in"]),
        ClipboardBackend::Xsel => ("xsel", vec!["--clipboard", "--input"]),
        ClipboardBackend::None => return None,
    };
    Some(CommandSpec {
        program: program.to_owned(),
        args: args.into_iter().map(str::to_owned).collect(),
        env_overrides: Vec::new(),
        stdin_secret: Some(secret.clone()),
    })
}

/// Builds a clipboard read command used to check whether the clipboard still holds the copied password.
pub fn build_clipboard_read_spec(backend: ClipboardBackend) -> Option<CommandSpec> {
    let (program, args) = match backend {
        ClipboardBackend::WlCopy => ("wl-paste", vec!["--no-newline"]),
        ClipboardBackend::Xclip => ("xclip", vec!["-selection", "clipboard", "-out"]),
        ClipboardBackend::Xsel => ("xsel", vec!["--clipboard", "--output"]),
        ClipboardBackend::None => return None,
    };
    Some(CommandSpec {
        program: program.to_owned(),
        args: args.into_iter().map(str::to_owned).collect(),
        env_overrides: Vec::new(),
        stdin_secret: None,
    })
}

/// Builds a clipboard clear command.
pub fn build_clipboard_clear_spec(backend: ClipboardBackend) -> Option<CommandSpec> {
    let (program, args) = match backend {
        ClipboardBackend::WlCopy => ("wl-copy", vec!["--clear"]),
        ClipboardBackend::Xclip => ("xclip", vec!["-selection", "clipboard", "-in"]),
        ClipboardBackend::Xsel => ("xsel", vec!["--clipboard", "--clear"]),
        ClipboardBackend::None => return None,
    };
    Some(CommandSpec {
        program: program.to_owned(),
        args: args.into_iter().map(str::to_owned).collect(),
        env_overrides: Vec::new(),
        stdin_secret: if backend == ClipboardBackend::Xclip {
            Some(Sensitive::default())
        } else {
            None
        },
    })
}

/// Returns `true` only when the clipboard still contains the exact copied secret (unchanged).
pub fn should_clear_clipboard(current_clipboard: &[u8], expected_secret: &[u8]) -> bool {
    !expected_secret.is_empty() && current_clipboard == expected_secret
}

/// Formats a privacy-safe count-only notification body. Never includes MACs, IPs, or device names.
pub fn format_join_notification(count: usize) -> Option<String> {
    match count {
        0 => None,
        1 => Some("1 new device joined your hotspot.".to_owned()),
        n => Some(format!("{n} new devices joined your hotspot.")),
    }
}

/// Rate-limits non-error desktop notifications to at most once every 10 seconds,
/// matching `NotificationGate.BalloonLimiter`.
#[derive(Clone, Debug, Default)]
pub struct NotificationLimiter {
    last_sent_ms: Option<u64>,
}

impl NotificationLimiter {
    pub fn allow(&mut self, now_ms: u64, is_error: bool) -> bool {
        if is_error {
            return true;
        }
        if let Some(prev) = self.last_sent_ms
            && now_ms.saturating_sub(prev) < NOTIFICATION_COOLDOWN_MS
        {
            return false;
        }
        self.last_sent_ms = Some(now_ms);
        true
    }
}

#[cfg(target_os = "linux")]
mod linux_desktop {
    use super::*;
    use crate::platform::wipe;
    use std::io::{self, Write};
    use std::process::{Command, Stdio};
    use std::thread;
    use std::time::Duration;

    fn has_binary(name: &str) -> bool {
        let path_var = std::env::var_os("PATH").unwrap_or_default();
        std::env::split_paths(&path_var).any(|dir| dir.join(name).is_file())
    }

    fn detect_backend() -> ClipboardBackend {
        let wl = std::env::var("WAYLAND_DISPLAY").ok();
        let x11 = std::env::var("DISPLAY").ok();
        select_clipboard_backend(
            wl.as_deref(),
            x11.as_deref(),
            has_binary("wl-copy") && has_binary("wl-paste"),
            has_binary("xclip"),
            has_binary("xsel"),
        )
    }

    fn run_clipboard_spec(spec: &CommandSpec) -> io::Result<Sensitive> {
        let mut cmd = Command::new(&spec.program);
        cmd.args(&spec.args);
        cmd.stdout(Stdio::piped()).stderr(Stdio::null());
        if spec.stdin_secret.is_some() {
            cmd.stdin(Stdio::piped());
        } else {
            cmd.stdin(Stdio::null());
        }
        let mut child = cmd.spawn()?;
        if let Some(secret) = &spec.stdin_secret
            && let Some(mut stdin) = child.stdin.take()
        {
            stdin.write_all(secret.as_bytes())?;
            stdin.flush()?;
        }
        let out = child.wait_with_output()?;
        if !out.status.success() {
            let mut stdout = out.stdout;
            wipe(&mut stdout);
            return Err(io::Error::other("Clipboard tool exited non-zero"));
        }
        Ok(Sensitive(out.stdout))
    }

    /// Copies a secret to the Wayland or X11 clipboard via stdin (never argv) and spawns
    /// a background thread that clears it after 60s only if the clipboard is unchanged.
    pub fn copy_secret_with_auto_clear(secret: Sensitive) -> io::Result<()> {
        let backend = detect_backend();
        let copy_spec = build_clipboard_copy_spec(backend, &secret).ok_or_else(|| {
            io::Error::new(
                io::ErrorKind::NotFound,
                "No supported clipboard tool found (install wl-clipboard or xclip)",
            )
        })?;
        let _ = run_clipboard_spec(&copy_spec)?;

        thread::spawn(move || {
            let expected = secret;
            thread::sleep(Duration::from_secs(CLIPBOARD_CLEAR_SECS));
            if let Some(read_spec) = build_clipboard_read_spec(backend)
                && let Ok(current) = run_clipboard_spec(&read_spec)
                && should_clear_clipboard(current.as_bytes(), expected.as_bytes())
                && let Some(clear_spec) = build_clipboard_clear_spec(backend)
            {
                let _ = run_clipboard_spec(&clear_spec);
            }
            // `expected` is dropped and wiped here.
        });
        Ok(())
    }

    pub fn send_join_notification(count: usize) {
        let Some(body) = format_join_notification(count) else {
            return;
        };
        let _ = Command::new("notify-send")
            .args([
                "--app-name",
                "One Click Hotspot",
                "--icon",
                "network-wireless-hotspot",
                "One Click Hotspot",
                &body,
            ])
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .status();
    }
}

#[cfg(target_os = "linux")]
pub use linux_desktop::{copy_secret_with_auto_clear, send_join_notification};

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn clipboard_backend_prefers_wayland_then_x11_and_keeps_secret_out_of_argv() {
        assert_eq!(
            select_clipboard_backend(Some("wayland-0"), Some(":0"), true, true, true),
            ClipboardBackend::WlCopy
        );
        assert_eq!(
            select_clipboard_backend(None, Some(":0"), true, true, true),
            ClipboardBackend::Xclip
        );
        assert_eq!(
            select_clipboard_backend(None, Some(":0"), false, false, true),
            ClipboardBackend::Xsel
        );
        assert_eq!(
            select_clipboard_backend(None, None, true, true, true),
            ClipboardBackend::None
        );

        let secret = Sensitive::from("pass-1234-5678-abcd".to_owned());
        let spec = build_clipboard_copy_spec(ClipboardBackend::WlCopy, &secret).unwrap();
        for arg in &spec.args {
            assert!(!arg.contains("pass-1234"));
        }
        assert_eq!(
            spec.stdin_secret.as_ref().unwrap().as_bytes(),
            b"pass-1234-5678-abcd"
        );
    }

    #[test]
    fn clipboard_auto_clear_only_clears_when_unchanged() {
        assert!(should_clear_clipboard(b"secret-pw", b"secret-pw"));
        assert!(!should_clear_clipboard(b"something-else", b"secret-pw"));
        assert!(!should_clear_clipboard(b"", b""));
    }

    #[test]
    fn join_notification_is_count_only_and_rate_limited() {
        assert_eq!(format_join_notification(0), None);
        assert_eq!(
            format_join_notification(1).as_deref(),
            Some("1 new device joined your hotspot.")
        );
        assert_eq!(
            format_join_notification(3).as_deref(),
            Some("3 new devices joined your hotspot.")
        );

        let mut limiter = NotificationLimiter::default();
        assert!(limiter.allow(1_000, false));
        assert!(!limiter.allow(5_000, false));
        assert!(limiter.allow(5_000, true)); // errors bypass cooldown
        assert!(limiter.allow(11_000, false));
    }
}
