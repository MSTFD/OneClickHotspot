use oneclick_hotspot::cli::{self, Action, Exit};
use oneclick_hotspot::controller::{HotspotController, render_qr_unicode};
use oneclick_hotspot::diagnose;
use oneclick_hotspot::ipc::{
    self, CMD_OFF, CMD_ON, CMD_TOGGLE, REPLY_BUSY, REPLY_METERED, REPLY_OK, StatusPayload,
};
use oneclick_hotspot::platform::{LinuxPlatform, Network, State};
use oneclick_hotspot::storage::{self, XdgPaths};
use std::process;

fn exit_from_reply(reply: u8, reason: &str) -> Exit {
    match reply {
        REPLY_OK => Exit::Ok,
        REPLY_METERED => {
            eprintln!("Turn on in the app window to confirm data cost on a metered connection.");
            Exit::MeteredConsentRequired
        }
        REPLY_BUSY => {
            eprintln!("The hotspot is busy or controlled by an elevated instance.");
            Exit::BusyOrElevated
        }
        _ => {
            if reason.is_empty() {
                eprintln!("The hotspot command failed.");
            } else {
                eprintln!("{reason}");
            }
            Exit::Failed
        }
    }
}

#[cfg(target_os = "linux")]
fn run_linux_app(action: Action<'_>) -> i32 {
    use oneclick_hotspot::ipc::{IpcReply, IpcRequest, IpcServer};
    use oneclick_hotspot::system::{RealLinux, run_privileged_admin};
    use std::path::PathBuf;
    use std::process::{Command, Stdio};
    use std::thread;
    use std::time::{Duration, Instant};

    let paths = XdgPaths::resolve().ok();

    match action {
        Action::Admin(verbs) => run_privileged_admin(verbs),
        Action::Status => {
            let mut platform = RealLinux::default();
            match platform.snapshot() {
                Ok(snap) => {
                    println!(
                        "{}",
                        cli::format_status(snap.state, snap.clients.len() as i32, snap.max_clients)
                    );
                    cli::status_exit(snap.state).code()
                }
                Err(e) => {
                    eprintln!("Couldn't read hotspot status: {e}");
                    Exit::Error.code()
                }
            }
        }
        Action::Json => {
            let mut platform = RealLinux::default();
            let snap = match platform.snapshot() {
                Ok(s) => s,
                Err(e) => {
                    println!("{}", ipc::encode_result_json(false, 6, &e.to_string()));
                    return Exit::Error.code();
                }
            };
            let net = platform.network().ok().flatten();
            let cfg = paths.as_ref().map(storage::load_config).unwrap_or_default();
            let startup = paths.as_ref().is_some_and(storage::is_autostart_enabled);
            let json = ipc::encode_status_json(&StatusPayload {
                state: snap.state,
                clients: &snap.clients,
                max_clients: snap.max_clients,
                sources: &snap.sources,
                chosen_source: cfg.source.as_deref(),
                ssid: net.as_ref().map_or("", |n| n.ssid.as_str()),
                band: net.as_ref().map_or(cfg.band.as_str(), |n| n.band.as_str()),
                sae: net.as_ref().map_or(cfg.sae, |n| n.sae),
                has_password: net.is_some(),
                auto_off_minutes: cfg.auto_off,
                auto_off_remaining_s: 0,
                notify_join: cfg.notify_join,
                startup,
                message: "",
            });
            println!("{json}");
            cli::status_exit(snap.state).code()
        }
        Action::Diagnose => {
            let mut ctrl = HotspotController::new(RealLinux::default());
            match ctrl.diagnose() {
                Ok(checks) => {
                    print!("{}", diagnose::format_report(&checks));
                    let has_fail = checks.iter().any(|c| c.verdict == diagnose::Verdict::Fail);
                    if has_fail {
                        Exit::Error.code()
                    } else {
                        Exit::Ok.code()
                    }
                }
                Err(e) => {
                    eprintln!("Couldn't run diagnostics: {e}");
                    Exit::Error.code()
                }
            }
        }
        Action::Qr => {
            let mut platform = RealLinux::default();
            match platform.network() {
                Ok(Some(net)) => match render_qr_unicode(&net) {
                    Ok(art) => {
                        print!("{art}");
                        Exit::Ok.code()
                    }
                    Err(_) => {
                        eprintln!("Saved Wi-Fi credentials are invalid; cannot render QR code.");
                        Exit::Error.code()
                    }
                },
                Ok(None) => {
                    eprintln!("No hotspot profile saved yet.");
                    Exit::Off.code()
                }
                Err(e) => {
                    eprintln!("Couldn't read saved Wi-Fi credentials: {e}");
                    Exit::Error.code()
                }
            }
        }
        Action::On | Action::Off | Action::Toggle => {
            let cmd = match action {
                Action::On => CMD_ON,
                Action::Off => CMD_OFF,
                _ => CMD_TOGGLE,
            };
            if let Ok(sock) = ipc::default_socket_path()
                && let Ok(reply) = ipc::send_binary(&sock, cmd, Duration::from_secs(30))
            {
                return exit_from_reply(reply, "").code();
            }
            let mut ctrl = HotspotController::new(RealLinux::default());
            if let Some(p) = &paths {
                let cfg = storage::load_config(p);
                ctrl.set_chosen_source(cfg.source);
                ctrl.set_auto_off_minutes(cfg.auto_off);
            }
            ctrl.set_interactive(false);
            let reply = ctrl.run_headless_command(cmd);
            exit_from_reply(reply, ctrl.message()).code()
        }
        Action::Gui => {
            // Try launching sibling or PATH-installed native GTK4 GUI (`oneclick-hotspot-gui`).
            let candidate = std::env::current_exe()
                .ok()
                .and_then(|p| p.parent().map(|d| d.join("oneclick-hotspot-gui")));
            let gui_bin = candidate
                .filter(|p| p.is_file())
                .unwrap_or_else(|| PathBuf::from("oneclick-hotspot-gui"));
            if Command::new(&gui_bin)
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .spawn()
                .is_ok()
            {
                return Exit::Ok.code();
            }
            // Headless fallback: print current status and CLI hint.
            let mut platform = RealLinux::default();
            match platform.snapshot() {
                Ok(snap) => {
                    println!(
                        "{}",
                        cli::format_status(snap.state, snap.clients.len() as i32, snap.max_clients)
                    );
                    eprintln!("{}", cli::HELP);
                    cli::status_exit(snap.state).code()
                }
                Err(e) => {
                    eprintln!("Couldn't start GUI or read status: {e}");
                    Exit::Error.code()
                }
            }
        }
        Action::Tray => {
            let sock = match ipc::default_socket_path() {
                Ok(s) => s,
                Err(e) => {
                    eprintln!("Cannot start daemon without XDG_RUNTIME_DIR: {e}");
                    return Exit::Error.code();
                }
            };
            let server = match IpcServer::bind(&sock) {
                Ok(s) => s,
                Err(e) if e.kind() == std::io::ErrorKind::AddrInUse => {
                    // Another instance is already running for this user.
                    return Exit::Ok.code();
                }
                Err(e) => {
                    eprintln!("Couldn't bind IPC socket: {e}");
                    return Exit::Error.code();
                }
            };

            let mut ctrl = HotspotController::new(RealLinux::default());
            let mut cfg = paths.as_ref().map(storage::load_config).unwrap_or_default();
            ctrl.set_chosen_source(cfg.source.clone());
            ctrl.set_auto_off_minutes(cfg.auto_off);
            ctrl.set_notify_new_devices(cfg.notify_join);
            if let Some(p) = &paths {
                storage::append_log(p, "Started One Click Hotspot Linux daemon.");
            }
            let _ = ctrl.poll();

            let mut last_poll = Instant::now();
            let mut last_tick = Instant::now();
            let mut prev_state = ctrl.state();

            loop {
                let _ = server.poll_once(|req| match req {
                    IpcRequest::Binary(cmd) => IpcReply::Byte(ctrl.run_headless_command(cmd)),
                    IpcRequest::Status => {
                        let _ = ctrl.poll();
                        let net = ctrl.platform_mut().network().ok().flatten();
                        let startup = paths.as_ref().is_some_and(storage::is_autostart_enabled);
                        let snap = ctrl.snapshot();
                        let json = ipc::encode_status_json(&StatusPayload {
                            state: ctrl.state(),
                            clients: &snap.clients,
                            max_clients: snap.max_clients,
                            sources: &snap.sources,
                            chosen_source: ctrl.chosen_source(),
                            ssid: net.as_ref().map_or("", |n| n.ssid.as_str()),
                            band: net.as_ref().map_or(cfg.band.as_str(), |n| n.band.as_str()),
                            sae: net.as_ref().map_or(cfg.sae, |n| n.sae),
                            has_password: net.is_some(),
                            auto_off_minutes: ctrl.auto_off_minutes(),
                            auto_off_remaining_s: ctrl.auto_off_remaining_ms() / 1000,
                            notify_join: ctrl.notify_new_devices(),
                            startup,
                            message: ctrl.message(),
                        });
                        IpcReply::Json(json)
                    }
                    IpcRequest::GetNetwork => {
                        let net = ctrl.platform_mut().network().ok().flatten();
                        IpcReply::SecretJson(ipc::encode_network_json(net.as_ref()))
                    }
                    IpcRequest::On { allow_metered } => {
                        ctrl.set_interactive(allow_metered);
                        let code = ctrl.turn_on(allow_metered);
                        IpcReply::Json(ipc::encode_result_json(
                            code == REPLY_OK,
                            code,
                            ctrl.message(),
                        ))
                    }
                    IpcRequest::Off => {
                        let code = ctrl.turn_off();
                        IpcReply::Json(ipc::encode_result_json(
                            code == REPLY_OK,
                            code,
                            ctrl.message(),
                        ))
                    }
                    IpcRequest::Toggle { allow_metered } => {
                        ctrl.set_interactive(allow_metered);
                        let code = if ctrl.state() == State::On {
                            ctrl.turn_off()
                        } else {
                            ctrl.turn_on(allow_metered)
                        };
                        IpcReply::Json(ipc::encode_result_json(
                            code == REPLY_OK,
                            code,
                            ctrl.message(),
                        ))
                    }
                    IpcRequest::Save {
                        ssid,
                        password,
                        band,
                        sae,
                        source,
                    } => {
                        if let Some(src) = source {
                            cfg.source = if src.is_empty() { None } else { Some(src) };
                            ctrl.set_chosen_source(cfg.source.clone());
                        }
                        cfg.band = band.clone();
                        cfg.sae = sae;
                        if let Some(p) = &paths {
                            let _ = storage::save_config(p, &cfg);
                        }
                        let net = Network {
                            ssid,
                            pass: password,
                            sae,
                            band,
                        };
                        match ctrl.save_network(&net) {
                            Ok(()) => IpcReply::Json(ipc::encode_result_json(
                                true,
                                REPLY_OK,
                                ctrl.message(),
                            )),
                            Err(e) => {
                                IpcReply::Json(ipc::encode_result_json(false, 6, &e.to_string()))
                            }
                        }
                    }
                    IpcRequest::SetOptions {
                        auto_off,
                        notify_join,
                        startup,
                        source,
                    } => {
                        if let Some(mins) = auto_off {
                            ctrl.set_auto_off_minutes(mins);
                            cfg.auto_off = ctrl.auto_off_minutes();
                        }
                        if let Some(notify) = notify_join {
                            ctrl.set_notify_new_devices(notify);
                            cfg.notify_join = notify;
                        }
                        if let Some(src) = source {
                            cfg.source = if src.is_empty() { None } else { Some(src) };
                            ctrl.set_chosen_source(cfg.source.clone());
                        }
                        if let Some(p) = &paths {
                            let _ = storage::save_config(p, &cfg);
                            if let Some(en) = startup {
                                let exe = std::env::current_exe()
                                    .ok()
                                    .and_then(|e| e.to_str().map(str::to_owned))
                                    .unwrap_or_else(|| "oneclick-hotspot".to_owned());
                                let _ = storage::set_autostart(p, en, &exe);
                            }
                        }
                        IpcReply::Json(ipc::encode_result_json(true, REPLY_OK, "Options saved."))
                    }
                    IpcRequest::Diagnose => match ctrl.diagnose() {
                        Ok(checks) => IpcReply::Json(ipc::encode_diagnose_json(&checks)),
                        Err(e) => IpcReply::Json(ipc::encode_result_json(false, 6, &e.to_string())),
                    },
                    IpcRequest::Fix { verbs } => {
                        let refs: Vec<&str> = verbs.iter().map(String::as_str).collect();
                        match ctrl.run_admin_fixes(&refs) {
                            Ok(0) => IpcReply::Json(ipc::encode_result_json(
                                true,
                                REPLY_OK,
                                "Repairs completed.",
                            )),
                            Ok(mask) => IpcReply::Json(ipc::encode_result_json(
                                false,
                                6,
                                &format!("Some repairs failed (code {mask})."),
                            )),
                            Err(e) => {
                                IpcReply::Json(ipc::encode_result_json(false, 6, &e.to_string()))
                            }
                        }
                    }
                    IpcRequest::ExportBundle { path } => {
                        let Some(p) = &paths else {
                            return IpcReply::Json(ipc::encode_result_json(
                                false,
                                6,
                                "XDG paths unavailable",
                            ));
                        };
                        let checks = ctrl.diagnose().unwrap_or_default();
                        let net = ctrl.platform_mut().network().ok().flatten();
                        let mut owned_names: Vec<String> = ctrl
                            .snapshot()
                            .sources
                            .iter()
                            .map(|s| s.id.clone())
                            .collect();
                        if let Some(ref n) = net {
                            owned_names.push(n.ssid.clone());
                        }
                        let name_refs: Vec<&str> = owned_names.iter().map(String::as_str).collect();
                        let pass_str = net.as_ref().and_then(|n| n.pass.text().ok()).unwrap_or("");
                        match storage::write_support_bundle(
                            std::path::Path::new(&path),
                            p,
                            &checks,
                            &name_refs,
                            pass_str,
                        ) {
                            Ok(()) => IpcReply::Json(ipc::encode_result_json(
                                true,
                                REPLY_OK,
                                "Saved redacted support bundle.",
                            )),
                            Err(e) => {
                                IpcReply::Json(ipc::encode_result_json(false, 6, &e.to_string()))
                            }
                        }
                    }
                });

                let now = Instant::now();
                let elapsed_ms = now.duration_since(last_tick).as_millis() as u64;
                if elapsed_ms >= 1000 {
                    last_tick = now;
                    if ctrl.tick_auto_off(elapsed_ms)
                        && let Some(p) = &paths
                    {
                        storage::append_log(p, "Auto-off: turned the hotspot off.");
                    }
                }
                if now.duration_since(last_poll) >= Duration::from_secs(3) {
                    last_poll = now;
                    let _ = ctrl.poll();
                    if ctrl.state() != prev_state {
                        prev_state = ctrl.state();
                        if let Some(p) = &paths {
                            storage::append_log(p, &format!("Status: {}", prev_state.name()));
                        }
                    }
                }
                thread::sleep(Duration::from_millis(50));
            }
        }
        Action::Version | Action::Help | Action::Invalid => unreachable!(),
    }
}

#[cfg(not(target_os = "linux"))]
fn run_linux_app(_action: Action<'_>) -> i32 {
    eprintln!("The One Click Hotspot Linux backend requires a Linux host with NetworkManager.");
    let _ = (
        exit_from_reply,
        render_qr_unicode,
        HotspotController::<oneclick_hotspot::platform::FakeLinux>::new,
        diagnose::format_report,
        ipc::encode_result_json,
        StatusPayload {
            state: State::Off,
            clients: &[],
            max_clients: 8,
            sources: &[],
            chosen_source: None,
            ssid: "",
            band: "auto",
            sae: false,
            has_password: false,
            auto_off_minutes: 0,
            auto_off_remaining_s: 0,
            notify_join: false,
            startup: false,
            message: "",
        },
        Network {
            ssid: String::new(),
            pass: Default::default(),
            sae: false,
            band: String::new(),
        },
        XdgPaths::resolve,
        storage::load_config,
        CMD_ON,
        CMD_OFF,
        CMD_TOGGLE,
        REPLY_OK,
        REPLY_METERED,
        REPLY_BUSY,
        <oneclick_hotspot::platform::FakeLinux as LinuxPlatform>::is_root,
    );
    Exit::Error.code()
}

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let code = match cli::parse(&args) {
        Action::Version => {
            println!("oneclick-hotspot {}", cli::VERSION);
            Exit::Ok.code()
        }
        Action::Help => {
            println!("{}", cli::HELP);
            Exit::Ok.code()
        }
        Action::Invalid => {
            eprintln!("{}", cli::HELP);
            Exit::InvalidArgs.code()
        }
        action => run_linux_app(action),
    };
    process::exit(code);
}
