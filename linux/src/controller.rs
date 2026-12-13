use crate::diagnose::{self, Check};
use crate::ipc::{CMD_OFF, CMD_ON, CMD_TOGGLE, REPLY_BUSY, REPLY_FAILED, REPLY_METERED, REPLY_OK};
use crate::platform::{Client, LinuxPlatform, Network, Sensitive, Snapshot, Source, State, wipe};
use hotspot_core::{password_from_random16, pick_best_source, render_wifi_qr_modules};
use std::collections::HashSet;
use std::io;

pub const AUTO_OFF_CHOICES: [u32; 5] = [0, 30, 60, 120, 240];
pub const AUTO_OFF_WARN_MS: u64 = 5 * 60 * 1000;
const MAX_PASSWORD_ATTEMPTS: usize = 128;

pub fn normalize_auto_off_minutes(minutes: u32) -> u32 {
    if AUTO_OFF_CHOICES.contains(&minutes) {
        minutes
    } else {
        0
    }
}

/// Renders a Wi-Fi QR code into crisp UTF-8 half-block terminal art (`▀`, `▄`, `█`, ` `)
/// with dark modules on a light background (4-module quiet zone already included by
/// `hotspot_core::render_wifi_qr_modules`).
pub fn render_qr_unicode(net: &Network) -> Result<String, i32> {
    net.validate().map_err(|_| -87)?;
    let pass = net.pass.text().map_err(|_| -87)?;
    let (side, modules) = render_wifi_qr_modules(&net.ssid, pass, net.sae)?;
    let mut out = String::with_capacity((side + 1) * side.div_ceil(2) * 3);
    let mut y = 0;
    while y < side {
        for x in 0..side {
            let top_dark = modules[y * side + x];
            let bot_dark = if y + 1 < side {
                modules[(y + 1) * side + x]
            } else {
                false
            };
            // On a typical dark terminal, light background uses full/half white blocks
            // and dark modules use space; on light terminals inverted blocks also scan.
            // Using standard dark-module glyphs ('█','▀','▄',' ') prints dark modules
            // cleanly on light backgrounds.
            let ch = match (top_dark, bot_dark) {
                (true, true) => '█',
                (true, false) => '▀',
                (false, true) => '▄',
                (false, false) => ' ',
            };
            out.push(ch);
        }
        out.push('\n');
        y += 2;
    }
    Ok(out)
}

pub struct HotspotController<P: LinuxPlatform> {
    platform: P,
    busy: bool,
    state: State,
    wanted: bool,
    message: String,
    metered_blocked: bool,
    interactive: bool,
    chosen_source: Option<String>,
    sharing_source_id: Option<String>,
    auto_off_minutes: u32,
    auto_off_remaining_ms: u64,
    auto_off_active: bool,
    auto_off_warned: bool,
    notify_new_devices: bool,
    seen_macs: HashSet<String>,
    clients_seeded: bool,
    last_snapshot: Snapshot,
}

impl<P: LinuxPlatform> HotspotController<P> {
    pub fn new(platform: P) -> Self {
        Self {
            platform,
            busy: false,
            state: State::Unknown,
            wanted: false,
            message: String::new(),
            metered_blocked: false,
            interactive: true,
            chosen_source: None,
            sharing_source_id: None,
            auto_off_minutes: 0,
            auto_off_remaining_ms: 0,
            auto_off_active: false,
            auto_off_warned: false,
            notify_new_devices: false,
            seen_macs: HashSet::new(),
            clients_seeded: false,
            last_snapshot: Snapshot::default(),
        }
    }

    pub fn platform(&self) -> &P {
        &self.platform
    }

    pub fn platform_mut(&mut self) -> &mut P {
        &mut self.platform
    }

    pub fn busy(&self) -> bool {
        self.busy
    }

    pub fn state(&self) -> State {
        self.state
    }

    pub fn wanted(&self) -> bool {
        self.wanted
    }

    pub fn message(&self) -> &str {
        &self.message
    }

    pub fn metered_blocked(&self) -> bool {
        self.metered_blocked
    }

    pub fn interactive(&self) -> bool {
        self.interactive
    }

    pub fn set_interactive(&mut self, interactive: bool) {
        self.interactive = interactive;
    }

    pub fn chosen_source(&self) -> Option<&str> {
        self.chosen_source.as_deref()
    }

    pub fn set_chosen_source(&mut self, source_id: Option<String>) {
        self.chosen_source = source_id.filter(|s| !s.is_empty());
    }

    pub fn sharing_source(&self) -> Option<&str> {
        self.sharing_source_id.as_deref()
    }

    pub fn auto_off_minutes(&self) -> u32 {
        self.auto_off_minutes
    }

    pub fn auto_off_remaining_ms(&self) -> u64 {
        if self.auto_off_active {
            self.auto_off_remaining_ms
        } else {
            0
        }
    }

    pub fn set_auto_off_minutes(&mut self, minutes: u32) {
        self.auto_off_minutes = normalize_auto_off_minutes(minutes);
        if self.auto_off_minutes > 0 && (self.wanted || self.state == State::On) {
            self.arm_auto_off();
        } else {
            self.clear_auto_off();
        }
    }

    pub fn notify_new_devices(&self) -> bool {
        self.notify_new_devices
    }

    pub fn set_notify_new_devices(&mut self, enabled: bool) {
        self.notify_new_devices = enabled;
        if !enabled {
            self.seen_macs.clear();
            self.clients_seeded = false;
        }
    }

    pub fn snapshot(&self) -> &Snapshot {
        &self.last_snapshot
    }

    pub fn clients(&self) -> &[Client] {
        &self.last_snapshot.clients
    }

    fn arm_auto_off(&mut self) {
        if self.auto_off_minutes > 0 {
            self.auto_off_active = true;
            self.auto_off_remaining_ms = u64::from(self.auto_off_minutes) * 60_000;
            self.auto_off_warned = false;
        } else {
            self.clear_auto_off();
        }
    }

    fn clear_auto_off(&mut self) {
        self.auto_off_active = false;
        self.auto_off_remaining_ms = 0;
        self.auto_off_warned = false;
    }

    /// Selects the best online source using `hotspot_core::pick_best_source`.
    pub fn pick_source(&self, sources: &[Source]) -> Option<usize> {
        let flags: Vec<u32> = sources
            .iter()
            .map(|s| s.selection_flags(self.chosen_source.as_deref() == Some(s.id.as_str())))
            .collect();
        pick_best_source(&flags)
    }

    /// Polls live platform state, tracks session-only new-device MACs, and performs
    /// source auto-follow when the previously shared uplink drops while hotspot is active.
    pub fn poll(&mut self) -> io::Result<Snapshot> {
        let snap = self.platform.snapshot()?;
        self.state = snap.state;

        if snap.state == State::On {
            self.track_new_clients(&snap.clients);
            if self.wanted && !self.busy {
                self.auto_follow_source(&snap);
            }
        } else {
            self.seen_macs.clear();
            self.clients_seeded = false;
            if snap.state == State::Off {
                self.sharing_source_id = None;
                self.clear_auto_off();
            }
        }

        self.last_snapshot = snap.clone();
        Ok(snap)
    }

    fn track_new_clients(&mut self, clients: &[Client]) {
        if !self.notify_new_devices {
            return;
        }
        if !self.clients_seeded {
            self.seen_macs.clear();
            for c in clients {
                if !c.mac.is_empty() {
                    self.seen_macs.insert(c.mac.clone());
                }
            }
            self.clients_seeded = true;
            return;
        }
        let mut newly_joined = 0usize;
        for c in clients {
            if !c.mac.is_empty() && self.seen_macs.insert(c.mac.clone()) {
                newly_joined += 1;
            }
        }
        if newly_joined > 0 {
            // Privacy rule: notifications report ONLY the count, never MACs, IPs, or names.
            self.platform.notify(newly_joined);
        }
    }

    fn auto_follow_source(&mut self, snap: &Snapshot) {
        let Some(current_id) = self.sharing_source_id.as_deref() else {
            return;
        };
        let still_online = snap.sources.iter().any(|s| s.id == current_id && s.online);
        if still_online {
            return;
        }
        let Some(next_idx) = self.pick_source(&snap.sources) else {
            return;
        };
        let next = snap.sources[next_idx].clone();
        if next.metered {
            // Never silently switch to a metered source without consent.
            self.metered_blocked = true;
            self.message =
                "The shared connection dropped and the remaining connection is metered.".to_owned();
            return;
        }
        if self.platform.start(&next).is_ok() {
            self.sharing_source_id = Some(next.id);
            self.message = "Switched to an available internet connection.".to_owned();
        }
    }

    /// Advances the auto-off countdown by `elapsed_ms`. Returns `true` if the countdown
    /// expired and triggered an automatic turn-off.
    pub fn tick_auto_off(&mut self, elapsed_ms: u64) -> bool {
        if !self.auto_off_active || self.state != State::On {
            return false;
        }
        self.auto_off_remaining_ms = self.auto_off_remaining_ms.saturating_sub(elapsed_ms);
        if self.auto_off_remaining_ms == 0 {
            self.clear_auto_off();
            let _ = self.turn_off();
            if self.state == State::Off {
                self.message = "Auto-off turned the hotspot off.".to_owned();
            }
            return true;
        }
        if self.auto_off_remaining_ms <= AUTO_OFF_WARN_MS && !self.auto_off_warned {
            self.auto_off_warned = true;
            self.message = "Auto-off will turn the hotspot off in 5 minutes.".to_owned();
        }
        false
    }

    /// Serialized turn-on transition with metered consent gating.
    pub fn turn_on(&mut self, allow_metered: bool) -> u8 {
        if self.busy {
            return REPLY_BUSY;
        }
        self.busy = true;
        self.metered_blocked = false;
        self.wanted = true;
        self.state = State::Starting;

        let result = self.turn_on_inner(allow_metered);
        self.busy = false;
        result
    }

    fn turn_on_inner(&mut self, allow_metered: bool) -> u8 {
        let snap = match self.platform.snapshot() {
            Ok(s) => s,
            Err(e) => {
                self.state = State::Error;
                self.wanted = false;
                self.message = format!("Couldn't read network state: {e}");
                return REPLY_FAILED;
            }
        };
        self.last_snapshot = snap.clone();

        if snap.state == State::On {
            self.state = State::On;
            self.message = "Hotspot is on.".to_owned();
            if !self.auto_off_active {
                self.arm_auto_off();
            }
            return REPLY_OK;
        }

        let Some(idx) = self.pick_source(&snap.sources) else {
            self.state = State::Error;
            self.wanted = false;
            self.message = "No active internet connection is available to share.".to_owned();
            return REPLY_FAILED;
        };
        let source = snap.sources[idx].clone();

        if source.metered && (!self.interactive || !allow_metered) {
            self.state = State::Off;
            self.wanted = false;
            self.metered_blocked = true;
            self.message =
                "The hotspot stayed off so it won't use a metered connection.".to_owned();
            return REPLY_METERED;
        }

        match self.platform.start(&source) {
            Ok(()) => {
                self.state = State::On;
                self.sharing_source_id = Some(source.id);
                self.seen_macs.clear();
                self.clients_seeded = false;
                self.arm_auto_off();
                self.message = "Hotspot is on.".to_owned();
                if let Ok(updated) = self.platform.snapshot() {
                    self.track_new_clients(&updated.clients);
                    self.last_snapshot = updated;
                }
                REPLY_OK
            }
            Err(e) => {
                self.state = State::Error;
                self.wanted = false;
                self.message = format!("Couldn't start the hotspot: {e}");
                REPLY_FAILED
            }
        }
    }

    /// Serialized turn-off transition.
    pub fn turn_off(&mut self) -> u8 {
        if self.busy {
            return REPLY_BUSY;
        }
        self.busy = true;
        self.wanted = false;
        self.metered_blocked = false;
        self.state = State::Stopping;

        let result = match self.platform.stop() {
            Ok(()) => {
                self.state = State::Off;
                self.sharing_source_id = None;
                self.seen_macs.clear();
                self.clients_seeded = false;
                self.clear_auto_off();
                self.last_snapshot.state = State::Off;
                self.last_snapshot.clients.clear();
                self.message = "Hotspot is off.".to_owned();
                REPLY_OK
            }
            Err(e) => {
                self.state = State::Error;
                self.message = format!("Couldn't stop the hotspot: {e}");
                REPLY_FAILED
            }
        };
        self.busy = false;
        result
    }

    /// Executes a headless command byte (`CMD_ON`, `CMD_OFF`, `CMD_TOGGLE`) matching
    /// Windows `HotspotController.RunHeadlessCommand`: never grants metered consent implicitly.
    pub fn run_headless_command(&mut self, cmd: u8) -> u8 {
        if self.busy {
            return REPLY_BUSY;
        }
        let prev_interactive = self.interactive;
        self.interactive = false;
        let reply = match cmd {
            CMD_ON => self.turn_on(false),
            CMD_OFF => self.turn_off(),
            CMD_TOGGLE => {
                let currently_on = self.wanted
                    || self.state == State::On
                    || self.platform.snapshot().is_ok_and(|s| s.state == State::On);
                if currently_on {
                    self.turn_off()
                } else {
                    self.turn_on(false)
                }
            }
            _ => REPLY_FAILED,
        };
        self.interactive = prev_interactive;
        reply
    }

    /// Saves validated hotspot credentials, restarting the hotspot if it was active.
    pub fn save_network(&mut self, net: &Network) -> io::Result<()> {
        if self.busy {
            return Err(io::Error::new(
                io::ErrorKind::WouldBlock,
                "Controller is busy",
            ));
        }
        net.validate().map_err(|_| {
            io::Error::new(io::ErrorKind::InvalidInput, "Invalid Wi-Fi credentials")
        })?;
        self.busy = true;
        let was_on =
            self.state == State::On || self.platform.snapshot().is_ok_and(|s| s.state == State::On);

        let res = (|| -> io::Result<()> {
            if was_on {
                self.platform.stop()?;
            }
            self.platform.configure(net)?;
            if was_on {
                let snap = self.platform.snapshot()?;
                if let Some(idx) = self.pick_source(&snap.sources) {
                    let src = snap.sources[idx].clone();
                    if !src.metered {
                        self.platform.start(&src)?;
                        self.state = State::On;
                        self.sharing_source_id = Some(src.id);
                    }
                }
            }
            Ok(())
        })();

        self.busy = false;
        if let Err(ref e) = res {
            self.message = format!("Couldn't save hotspot settings: {e}");
        } else {
            self.message = "Saved hotspot settings.".to_owned();
        }
        res
    }

    /// Generates an unbiased 19-char (`xxxx-xxxx-xxxx-xxxx`) password using OS CSPRNG
    /// and `hotspot_core::password_from_random16`, without saving or revealing it.
    pub fn generate_password(&mut self) -> io::Result<Sensitive> {
        let mut block = [0u8; 16];
        for _ in 0..MAX_PASSWORD_ATTEMPTS {
            self.platform.random(&mut block)?;
            if let Some(pw) = password_from_random16(&block) {
                wipe(&mut block);
                return Ok(Sensitive::from(pw));
            }
            wipe(&mut block);
        }
        Err(io::Error::other(
            "CSPRNG rejection sampling exceeded maximum retries",
        ))
    }

    pub fn diagnose(&mut self) -> io::Result<Vec<Check>> {
        let snap = self.platform.snapshot()?;
        let facts = self.platform.facts(&snap);
        Ok(diagnose::run_diagnostics(&facts))
    }

    pub fn run_admin_fixes(&mut self, verbs: &[&str]) -> io::Result<i32> {
        if self.busy {
            return Err(io::Error::new(
                io::ErrorKind::WouldBlock,
                "Controller is busy",
            ));
        }
        self.busy = true;
        let res = self.platform.run_admin(verbs);
        self.busy = false;
        res
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::platform::FakeLinux;

    fn eth_source(metered: bool) -> Source {
        Source {
            id: "Wired".to_owned(),
            device: "eth0".to_owned(),
            physical: true,
            default: true,
            metered,
            online: true,
        }
    }

    #[test]
    fn headless_on_blocks_metered_with_code_4() {
        let mut fake = FakeLinux::default();
        fake.current.sources.push(eth_source(true));
        let mut ctrl = HotspotController::new(fake);

        assert_eq!(ctrl.run_headless_command(CMD_ON), REPLY_METERED);
        assert!(ctrl.metered_blocked());
        assert_eq!(ctrl.state(), State::Off);
        assert!(ctrl.platform().starts.is_empty());

        // Interactive with explicit consent succeeds
        ctrl.set_interactive(true);
        assert_eq!(ctrl.turn_on(true), REPLY_OK);
        assert_eq!(ctrl.state(), State::On);
        assert_eq!(ctrl.platform().starts, vec!["Wired"]);
    }

    #[test]
    fn toggle_and_auto_off_countdown_behave_accurately() {
        let mut fake = FakeLinux::default();
        fake.current.sources.push(eth_source(false));
        let mut ctrl = HotspotController::new(fake);
        ctrl.set_auto_off_minutes(30);

        assert_eq!(ctrl.run_headless_command(CMD_TOGGLE), REPLY_OK);
        assert_eq!(ctrl.state(), State::On);
        assert_eq!(ctrl.auto_off_remaining_ms(), 30 * 60_000);

        // Advance 25 minutes -> 5 minutes left triggers warning
        assert!(!ctrl.tick_auto_off(25 * 60_000));
        assert!(ctrl.message().contains("5 minutes"));
        assert_eq!(ctrl.state(), State::On);

        // Advance final 5 minutes -> turns off
        assert!(ctrl.tick_auto_off(5 * 60_000));
        assert_eq!(ctrl.state(), State::Off);
        assert_eq!(ctrl.platform().stops, 1);
    }

    #[test]
    fn source_auto_follow_switches_when_active_source_drops() {
        let mut fake = FakeLinux::default();
        fake.current.sources.push(eth_source(false));
        fake.current.sources.push(Source {
            id: "USB-Tether".to_owned(),
            device: "usb0".to_owned(),
            physical: true,
            default: false,
            metered: false,
            online: true,
        });
        let mut ctrl = HotspotController::new(fake);
        assert_eq!(ctrl.turn_on(false), REPLY_OK);
        assert_eq!(ctrl.sharing_source(), Some("Wired"));

        // Wired drops offline
        ctrl.platform_mut().current.sources[0].online = false;
        ctrl.poll().unwrap();
        assert_eq!(ctrl.sharing_source(), Some("USB-Tether"));
        assert_eq!(ctrl.platform().starts, vec!["Wired", "USB-Tether"]);
    }

    #[test]
    fn new_device_tracking_alerts_count_only_and_seeds_baseline() {
        let mut fake = FakeLinux::default();
        fake.current.sources.push(eth_source(false));
        fake.current.clients.push(Client {
            mac: "AA:BB:CC:DD:EE:01".to_owned(),
            name: "InitialPhone".to_owned(),
            address: "10.42.0.10".to_owned(),
        });
        let mut ctrl = HotspotController::new(fake);
        ctrl.set_notify_new_devices(true);
        assert_eq!(ctrl.turn_on(false), REPLY_OK);
        // Baseline device seeded on start: no alert yet
        assert!(ctrl.platform().notifications.is_empty());

        // Two new devices join
        ctrl.platform_mut().current.clients.push(Client {
            mac: "AA:BB:CC:DD:EE:02".to_owned(),
            name: "Laptop".to_owned(),
            address: "10.42.0.11".to_owned(),
        });
        ctrl.platform_mut().current.clients.push(Client {
            mac: "AA:BB:CC:DD:EE:03".to_owned(),
            name: "Tablet".to_owned(),
            address: "10.42.0.12".to_owned(),
        });
        ctrl.poll().unwrap();
        assert_eq!(ctrl.platform().notifications, vec![2]);

        // Re-polling same devices produces no duplicate alerts
        ctrl.poll().unwrap();
        assert_eq!(ctrl.platform().notifications, vec![2]);
    }

    #[test]
    fn generate_password_retries_rejection_sampling_without_saving() {
        let mut fake = FakeLinux::default();
        // First block has 31 (rejected by alphabet len 31), second is valid
        fake.entropy.push_back([31; 16]);
        fake.entropy
            .push_back([0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15]);
        let mut ctrl = HotspotController::new(fake);

        let pw = ctrl.generate_password().unwrap();
        assert_eq!(pw.text().unwrap().len(), 19);
        assert!(ctrl.platform().saved.is_none());
    }

    #[test]
    fn render_qr_unicode_produces_scannable_block_art() {
        let net = Network {
            ssid: "OneClickTest".to_owned(),
            pass: Sensitive::from("abcd-efgh-2345-6789".to_owned()),
            sae: false,
            band: "auto".to_owned(),
        };
        let art = render_qr_unicode(&net).unwrap();
        assert!(art.contains('█') || art.contains('▀') || art.contains('▄'));
        assert!(art.lines().count() >= 14);
    }
}
