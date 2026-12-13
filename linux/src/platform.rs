use crate::diagnose::Facts;
use hotspot_core::{
    CredentialError, SecretBytes, render_wifi_qr_bgra, validate_credentials, wifi_qr_payload,
};
use std::collections::VecDeque;
use std::fmt;
use std::io;

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum State {
    On,
    Off,
    Starting,
    Stopping,
    Error,
    #[default]
    Unknown,
}

impl State {
    pub fn name(self) -> &'static str {
        match self {
            Self::On => "on",
            Self::Off => "off",
            Self::Starting => "starting",
            Self::Stopping => "stopping",
            Self::Error => "error",
            Self::Unknown => "unknown",
        }
    }
}

/// Overwrites every byte with zero using volatile writes and a SeqCst fence
/// so the compiler cannot elide clearing secret material.
pub fn wipe(data: &mut [u8]) {
    for b in data {
        // SAFETY: each pointer comes from an exclusive live byte reference.
        unsafe { std::ptr::write_volatile(b, 0) };
    }
    std::sync::atomic::compiler_fence(std::sync::atomic::Ordering::SeqCst);
}

/// Companion to `hotspot_core::SecretBytes` for I/O buffers, passphrases, and
/// generated passwords. Always erases on drop and never prints contents in `Debug`.
#[derive(Default, PartialEq, Eq)]
pub struct Sensitive(pub Vec<u8>);

impl Sensitive {
    pub fn from_bytes(bytes: &[u8]) -> Self {
        Self(bytes.to_vec())
    }

    pub fn as_bytes(&self) -> &[u8] {
        &self.0
    }

    pub fn is_empty(&self) -> bool {
        self.0.is_empty()
    }

    pub fn text(&self) -> io::Result<&str> {
        std::str::from_utf8(&self.0).map_err(|_| io::ErrorKind::InvalidData.into())
    }
}

impl Clone for Sensitive {
    fn clone(&self) -> Self {
        Self(self.0.clone())
    }
}

impl fmt::Debug for Sensitive {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("[redacted]")
    }
}

impl Drop for Sensitive {
    fn drop(&mut self) {
        wipe(&mut self.0);
    }
}

impl From<String> for Sensitive {
    fn from(value: String) -> Self {
        Self(value.into_bytes())
    }
}

#[derive(Clone, PartialEq, Eq)]
pub struct Network {
    pub ssid: String,
    pub pass: Sensitive,
    pub sae: bool,
    pub band: String,
}

impl fmt::Debug for Network {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Network")
            .field("ssid", &self.ssid)
            .field("pass", &"[redacted]")
            .field("sae", &self.sae)
            .field("band", &self.band)
            .finish()
    }
}

impl Network {
    pub fn validate(&self) -> Result<(), CredentialError> {
        let pass = self
            .pass
            .text()
            .map_err(|_| CredentialError::InvalidPassphrase)?;
        validate_credentials(&self.ssid, pass)
    }

    pub fn payload(&self) -> Result<SecretBytes, CredentialError> {
        self.validate()?;
        let pass = self
            .pass
            .text()
            .map_err(|_| CredentialError::InvalidPassphrase)?;
        Ok(wifi_qr_payload(&self.ssid, pass, self.sae))
    }

    pub fn image(&self, pixels: u32) -> Result<(u32, Sensitive), i32> {
        self.validate().map_err(|_| -87)?;
        let pass = self.pass.text().map_err(|_| -87)?;
        render_wifi_qr_bgra(&self.ssid, pass, self.sae, pixels)
            .map(|(n, data)| (n, Sensitive(data)))
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Source {
    pub id: String,
    pub device: String,
    pub physical: bool,
    pub default: bool,
    pub metered: bool,
    pub online: bool,
}

impl Source {
    /// Encodes the bitflags expected by `hotspot_core::pick_best_source`:
    /// bit 0: online, bit 1: physical, bit 2: system default, bit 3: user choice.
    pub fn selection_flags(&self, chosen: bool) -> u32 {
        u32::from(self.online)
            | (u32::from(self.physical) << 1)
            | (u32::from(self.default) << 2)
            | (u32::from(chosen) << 3)
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Client {
    pub mac: String,
    pub name: String,
    pub address: String,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Snapshot {
    pub state: State,
    pub clients: Vec<Client>,
    pub max_clients: i32,
    pub sources: Vec<Source>,
    pub ap: String,
    pub frequency_khz: Option<u32>,
}

pub trait LinuxPlatform {
    fn snapshot(&mut self) -> io::Result<Snapshot>;
    fn network(&mut self) -> io::Result<Option<Network>>;
    fn configure(&mut self, net: &Network) -> io::Result<()>;
    fn start(&mut self, source: &Source) -> io::Result<()>;
    fn stop(&mut self) -> io::Result<()>;
    fn facts(&mut self, snapshot: &Snapshot) -> Facts;
    fn random(&mut self, block: &mut [u8; 16]) -> io::Result<()>;
    fn notify(&mut self, count: usize);
    fn run_admin(&mut self, verbs: &[&str]) -> io::Result<i32>;
    fn is_root(&self) -> bool {
        false
    }
}

#[derive(Default)]
pub struct FakeLinux {
    pub current: Snapshot,
    pub saved: Option<Network>,
    pub diagnostic_facts: Facts,
    pub starts: Vec<String>,
    pub stops: usize,
    pub notifications: Vec<usize>,
    pub admin_calls: Vec<Vec<String>>,
    pub admin_exit: i32,
    pub failure: bool,
    pub configure_failure: bool,
    pub entropy: VecDeque<[u8; 16]>,
    pub root: bool,
}

impl LinuxPlatform for FakeLinux {
    fn snapshot(&mut self) -> io::Result<Snapshot> {
        Ok(self.current.clone())
    }

    fn network(&mut self) -> io::Result<Option<Network>> {
        Ok(self.saved.clone())
    }

    fn configure(&mut self, net: &Network) -> io::Result<()> {
        if self.configure_failure {
            return Err(io::Error::other("Configure failed"));
        }
        self.saved = Some(net.clone());
        Ok(())
    }

    fn start(&mut self, source: &Source) -> io::Result<()> {
        if self.failure {
            return Err(io::Error::other("Start failed"));
        }
        self.starts.push(source.id.clone());
        self.current.state = State::On;
        Ok(())
    }

    fn stop(&mut self) -> io::Result<()> {
        if self.failure {
            return Err(io::Error::other("Stop failed"));
        }
        self.stops += 1;
        self.current.state = State::Off;
        self.current.clients.clear();
        Ok(())
    }

    fn facts(&mut self, _snapshot: &Snapshot) -> Facts {
        self.diagnostic_facts.clone()
    }

    fn random(&mut self, block: &mut [u8; 16]) -> io::Result<()> {
        *block = self.entropy.pop_front().unwrap_or([0; 16]);
        Ok(())
    }

    fn notify(&mut self, count: usize) {
        self.notifications.push(count);
    }

    fn run_admin(&mut self, verbs: &[&str]) -> io::Result<i32> {
        self.admin_calls
            .push(verbs.iter().map(|v| (*v).to_owned()).collect());
        Ok(self.admin_exit)
    }

    fn is_root(&self) -> bool {
        self.root
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sensitive_debug_never_leaks_secret() {
        let s = Sensitive::from("super-secret-passphrase".to_owned());
        let dbg = format!("{s:?}");
        assert_eq!(dbg, "[redacted]");
        assert!(!dbg.contains("super-secret"));

        let net = Network {
            ssid: "MyAP".to_owned(),
            pass: s,
            sae: true,
            band: "5ghz".to_owned(),
        };
        let net_dbg = format!("{net:?}");
        assert!(!net_dbg.contains("super-secret"));
        assert!(net_dbg.contains("[redacted]"));
    }

    #[test]
    fn wipe_zeroes_buffer() {
        let mut buf = *b"sensitive-bytes!";
        wipe(&mut buf);
        assert_eq!(buf, [0u8; 16]);
    }
}
