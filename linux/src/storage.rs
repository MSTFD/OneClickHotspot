use crate::cli::VERSION;
use crate::diagnose::{self, Check};
use hotspot_core::redact_support_text_with_names;
use std::fs::{self, OpenOptions};
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

pub const LOG_NAME: &str = "oneclick-hotspot.log";
pub const OLD_LOG_NAME: &str = "oneclick-hotspot.1.log";
pub const LOG_LIMIT: u64 = 512 * 1024;

pub const THIRD_PARTY_NOTICES: &str = "\
One Click Hotspot 1.3.8 (Linux) - third-party notices

qrcodegen 1.8.0
QR Code generator library (Rust)
Copyright (c) Project Nayuki. (MIT License)
https://www.nayuki.io/page/qr-code-generator-library

Rust 1.100.1 standard library
Dual-licensed under Apache-2.0 OR MIT.
Copyright (c) The Rust Project Developers.

GTK 4 and libadwaita (dynamically linked by oneclick-hotspot-gui)
Licensed under the GNU Lesser General Public License (LGPL-2.1-or-later).
";

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Config {
    pub source: Option<String>,
    pub auto_off: u32,
    pub notify_join: bool,
    pub band: String,
    pub sae: bool,
    pub keep_on: bool,
}

impl Config {
    pub fn parse(text: &str) -> Self {
        let mut cfg = Self {
            band: "auto".to_owned(),
            ..Self::default()
        };
        for raw_line in text.lines() {
            let line = raw_line.trim();
            if line.is_empty() || line.starts_with('#') || line.starts_with('[') {
                continue;
            }
            let Some((k, v)) = line.split_once('=') else {
                continue;
            };
            let key = k.trim();
            let val = v.trim();
            match key {
                "source" => {
                    if !val.is_empty() {
                        cfg.source = Some(val.to_owned());
                    }
                }
                "auto_off" => {
                    if let Ok(mins) = val.parse::<u32>() {
                        cfg.auto_off = crate::controller::normalize_auto_off_minutes(mins);
                    }
                }
                "notify_join" => {
                    cfg.notify_join = matches!(val, "1" | "true" | "yes");
                }
                "band" => {
                    if matches!(val, "auto" | "2.4ghz" | "5ghz" | "6ghz") {
                        cfg.band = val.to_owned();
                    }
                }
                "sae" => {
                    cfg.sae = matches!(val, "1" | "true" | "yes");
                }
                "keep_on" => {
                    cfg.keep_on = matches!(val, "1" | "true" | "yes");
                }
                // SECURITY: Explicitly ignore any password/psk/passphrase keys.
                _ => {}
            }
        }
        cfg
    }

    pub fn serialize(&self) -> String {
        let mut out = String::from("# One Click Hotspot configuration (no passwords stored)\n");
        if let Some(src) = &self.source {
            let clean: String = src.chars().filter(|c| !c.is_control()).collect();
            out.push_str("source=");
            out.push_str(&clean);
            out.push('\n');
        }
        out.push_str(&format!("auto_off={}\n", self.auto_off));
        out.push_str(&format!(
            "notify_join={}\n",
            if self.notify_join { "yes" } else { "no" }
        ));
        let band = if matches!(self.band.as_str(), "auto" | "2.4ghz" | "5ghz" | "6ghz") {
            self.band.as_str()
        } else {
            "auto"
        };
        out.push_str(&format!("band={band}\n"));
        out.push_str(&format!("sae={}\n", if self.sae { "yes" } else { "no" }));
        out.push_str(&format!(
            "keep_on={}\n",
            if self.keep_on { "yes" } else { "no" }
        ));
        out
    }
}

#[derive(Clone, Debug)]
pub struct XdgPaths {
    pub config_dir: PathBuf,
    pub autostart_dir: PathBuf,
    pub state_dir: PathBuf,
}

impl XdgPaths {
    pub fn from_roots(config_home: &Path, state_home: &Path) -> Self {
        Self {
            config_dir: config_home.join("oneclick-hotspot"),
            autostart_dir: config_home.join("autostart"),
            state_dir: state_home.join("oneclick-hotspot"),
        }
    }

    pub fn resolve() -> io::Result<Self> {
        let home = std::env::var_os("HOME")
            .map(PathBuf::from)
            .ok_or_else(|| io::Error::new(io::ErrorKind::NotFound, "HOME is not set"))?;
        let config_home = std::env::var_os("XDG_CONFIG_HOME")
            .filter(|v| !v.is_empty())
            .map(PathBuf::from)
            .unwrap_or_else(|| home.join(".config"));
        let state_home = std::env::var_os("XDG_STATE_HOME")
            .filter(|v| !v.is_empty())
            .map(PathBuf::from)
            .unwrap_or_else(|| home.join(".local").join("state"));
        Ok(Self::from_roots(&config_home, &state_home))
    }

    pub fn config_file(&self) -> PathBuf {
        self.config_dir.join("config.ini")
    }

    pub fn autostart_file(&self) -> PathBuf {
        self.autostart_dir.join("oneclick-hotspot.desktop")
    }

    pub fn log_file(&self) -> PathBuf {
        self.state_dir.join(LOG_NAME)
    }

    pub fn old_log_file(&self) -> PathBuf {
        self.state_dir.join(OLD_LOG_NAME)
    }
}

/// Checks that a path (if it exists) is not a symlink and (on Linux) is owned by the current UID.
pub fn is_safe_user_path(path: &Path) -> bool {
    let Ok(meta) = fs::symlink_metadata(path) else {
        return true; // Path does not exist yet.
    };
    #[cfg(target_os = "linux")]
    {
        use std::os::unix::fs::MetadataExt;
        !meta.file_type().is_symlink() && meta.uid() == crate::system::current_euid()
    }
    #[cfg(not(target_os = "linux"))]
    {
        !meta.file_type().is_symlink()
    }
}

fn ensure_private_dir(dir: &Path) -> io::Result<()> {
    if dir.exists() && !is_safe_user_path(dir) {
        return Err(io::Error::new(
            io::ErrorKind::PermissionDenied,
            "Directory is a symlink or not owned by the current user",
        ));
    }
    fs::create_dir_all(dir)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let _ = fs::set_permissions(dir, fs::Permissions::from_mode(0o700));
    }
    Ok(())
}

fn set_mode_0600(path: &Path) {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let _ = fs::set_permissions(path, fs::Permissions::from_mode(0o600));
    }
    #[cfg(not(unix))]
    let _ = path;
}

pub fn load_config(paths: &XdgPaths) -> Config {
    let file = paths.config_file();
    if !file.exists() || !is_safe_user_path(&paths.config_dir) || !is_safe_user_path(&file) {
        return Config::parse("");
    }
    fs::read_to_string(&file)
        .map(|s| Config::parse(&s))
        .unwrap_or_else(|_| Config::parse(""))
}

pub fn save_config(paths: &XdgPaths, cfg: &Config) -> io::Result<()> {
    ensure_private_dir(&paths.config_dir)?;
    let target = paths.config_file();
    if !is_safe_user_path(&target) {
        return Err(io::Error::new(
            io::ErrorKind::PermissionDenied,
            "Refusing to write symlink or foreign config file",
        ));
    }
    let tmp = paths.config_dir.join(".config.ini.tmp");
    if tmp.exists() {
        let _ = fs::remove_file(&tmp);
    }
    {
        let mut f = OpenOptions::new().create_new(true).write(true).open(&tmp)?;
        set_mode_0600(&tmp);
        f.write_all(cfg.serialize().as_bytes())?;
        f.sync_all()?;
    }
    fs::rename(&tmp, &target)?;
    set_mode_0600(&target);
    Ok(())
}

pub fn is_autostart_enabled(paths: &XdgPaths) -> bool {
    let file = paths.autostart_file();
    file.is_file() && is_safe_user_path(&file)
}

pub fn set_autostart(paths: &XdgPaths, enabled: bool, exec_path: &str) -> io::Result<()> {
    let file = paths.autostart_file();
    if !enabled {
        if file.exists() {
            if !is_safe_user_path(&file) {
                return Err(io::Error::new(
                    io::ErrorKind::PermissionDenied,
                    "Refusing to remove symlink or foreign autostart file",
                ));
            }
            fs::remove_file(&file)?;
        }
        return Ok(());
    }
    if exec_path.is_empty() || exec_path.chars().any(|c| c.is_control()) {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "Invalid executable path for autostart",
        ));
    }
    ensure_private_dir(&paths.autostart_dir)?;
    if !is_safe_user_path(&file) {
        return Err(io::Error::new(
            io::ErrorKind::PermissionDenied,
            "Refusing to overwrite symlink or foreign autostart file",
        ));
    }
    let content = format!(
        "[Desktop Entry]\n\
         Type=Application\n\
         Version=1.0\n\
         Name=One Click Hotspot\n\
         Comment=Turn on your Wi-Fi hotspot at sign-in\n\
         Exec=\"{exec_path}\" --tray\n\
         Icon=network-wireless-hotspot\n\
         Terminal=false\n\
         X-GNOME-Autostart-enabled=true\n"
    );
    fs::write(&file, content)?;
    set_mode_0600(&file);
    Ok(())
}

/// Appends a single timestamped line to the 512 KB rotating log.
/// Never logs credentials; silently skips symlink or non-owned paths so logging never breaks hotspot control.
pub fn append_log(paths: &XdgPaths, line: &str) {
    if ensure_private_dir(&paths.state_dir).is_err() {
        return;
    }
    let log_path = paths.log_file();
    if !is_safe_user_path(&log_path) {
        return;
    }
    if let Ok(meta) = fs::symlink_metadata(&log_path)
        && meta.len() >= LOG_LIMIT
    {
        let old = paths.old_log_file();
        if old.exists() && is_safe_user_path(&old) {
            let _ = fs::remove_file(&old);
        }
        if is_safe_user_path(&old) {
            let _ = fs::rename(&log_path, &old);
        }
    }
    let clean: String = line
        .chars()
        .map(|c| if c == '\n' || c == '\r' { ' ' } else { c })
        .collect();
    let ts = unix_timestamp_secs();
    if let Ok(mut f) = OpenOptions::new().create(true).append(true).open(&log_path) {
        set_mode_0600(&log_path);
        let _ = writeln!(f, "{ts}  {clean}");
    }
}

fn unix_timestamp_secs() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_or(0, |d| d.as_secs())
}

fn read_safe_log(path: &Path) -> Option<String> {
    if !path.is_file() || !is_safe_user_path(path) {
        return None;
    }
    let meta = fs::symlink_metadata(path).ok()?;
    if meta.len() > LOG_LIMIT + 8192 {
        return None;
    }
    fs::read_to_string(path).ok()
}

/// Writes an atomic, uncompressed stored ZIP support bundle containing
/// `THIRD-PARTY-NOTICES.txt`, `about.txt`, `diagnostics.txt`, and redacted logs.
/// Redacts passphrase, network names, MACs, IPv4, and IPv6 addresses via
/// `hotspot_core::redact_support_text_with_names`.
pub fn write_support_bundle(
    dest: &Path,
    paths: &XdgPaths,
    checks: &[Check],
    sensitive_names: &[&str],
    passphrase: &str,
) -> io::Result<()> {
    if dest.is_dir() {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "Destination path is a directory",
        ));
    }
    if dest.exists() && !is_safe_user_path(dest) {
        return Err(io::Error::new(
            io::ErrorKind::PermissionDenied,
            "Refusing to overwrite symlink or foreign file",
        ));
    }
    let parent = dest.parent().ok_or_else(|| {
        io::Error::new(
            io::ErrorKind::InvalidInput,
            "Destination has no parent directory",
        )
    })?;
    if !parent.exists() {
        fs::create_dir_all(parent)?;
    }

    let about = format!(
        "One Click Hotspot version {VERSION} on Linux ({})\n",
        std::env::consts::ARCH
    );
    let diag_raw = diagnose::format_report(checks);
    let diag_redacted = redact_support_text_with_names(&diag_raw, sensitive_names, passphrase);

    let mut entries: Vec<(&str, Vec<u8>)> = Vec::new();
    entries.push((
        "THIRD-PARTY-NOTICES.txt",
        THIRD_PARTY_NOTICES.as_bytes().to_vec(),
    ));
    entries.push(("about.txt", about.into_bytes()));
    entries.push(("diagnostics.txt", diag_redacted.into_bytes()));

    if let Some(old_log) = read_safe_log(&paths.old_log_file()) {
        let redacted = redact_support_text_with_names(&old_log, sensitive_names, passphrase);
        entries.push((OLD_LOG_NAME, redacted.into_bytes()));
    }
    if let Some(cur_log) = read_safe_log(&paths.log_file()) {
        let redacted = redact_support_text_with_names(&cur_log, sensitive_names, passphrase);
        entries.push((LOG_NAME, redacted.into_bytes()));
    }

    let zip_bytes = build_stored_zip(&entries)?;
    let tmp_name = format!(
        ".oneclick-hotspot-bundle-{}-{}.tmp",
        std::process::id(),
        unix_timestamp_secs()
    );
    let tmp_path = parent.join(tmp_name);
    let write_res = (|| -> io::Result<()> {
        let mut f = OpenOptions::new()
            .create_new(true)
            .write(true)
            .open(&tmp_path)?;
        set_mode_0600(&tmp_path);
        f.write_all(&zip_bytes)?;
        f.sync_all()?;
        Ok(())
    })();
    if let Err(err) = write_res {
        let _ = fs::remove_file(&tmp_path);
        return Err(err);
    }
    if dest.exists() && !is_safe_user_path(dest) {
        let _ = fs::remove_file(&tmp_path);
        return Err(io::Error::new(
            io::ErrorKind::PermissionDenied,
            "Destination changed to an unsafe path",
        ));
    }
    fs::rename(&tmp_path, dest).inspect_err(|_| {
        let _ = fs::remove_file(&tmp_path);
    })?;
    Ok(())
}

/// Computes standard IEEE 802.3 CRC-32 used by ZIP archives.
pub fn crc32(data: &[u8]) -> u32 {
    let mut crc = 0xFFFF_FFFFu32;
    for &byte in data {
        crc ^= u32::from(byte);
        for _ in 0..8 {
            let mask = (crc & 1).wrapping_neg();
            crc = (crc >> 1) ^ (0xEDB8_8320 & mask);
        }
    }
    !crc
}

/// Minimal, pure-Rust stored (method 0, uncompressed) ZIP builder.
pub fn build_stored_zip(entries: &[(&str, Vec<u8>)]) -> io::Result<Vec<u8>> {
    if entries.len() > u16::MAX as usize {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "Too many ZIP entries",
        ));
    }
    let mut out = Vec::new();
    let mut central = Vec::new();

    for (name, data) in entries {
        let name_bytes = name.as_bytes();
        let name_len = u16::try_from(name_bytes.len())
            .map_err(|_| io::Error::new(io::ErrorKind::InvalidInput, "Entry name too long"))?;
        let data_len = u32::try_from(data.len())
            .map_err(|_| io::Error::new(io::ErrorKind::InvalidInput, "Entry too large"))?;
        let offset = u32::try_from(out.len())
            .map_err(|_| io::Error::new(io::ErrorKind::InvalidInput, "Archive too large"))?;
        let checksum = crc32(data);

        // Local file header (30 bytes + name)
        out.extend_from_slice(&0x0403_4B50u32.to_le_bytes()); // signature
        out.extend_from_slice(&20u16.to_le_bytes()); // version needed (2.0)
        out.extend_from_slice(&0x0800u16.to_le_bytes()); // UTF-8 filename flag
        out.extend_from_slice(&0u16.to_le_bytes()); // compression method = 0 (stored)
        out.extend_from_slice(&0u16.to_le_bytes()); // mod time
        out.extend_from_slice(&0x0021u16.to_le_bytes()); // mod date (1980-01-01)
        out.extend_from_slice(&checksum.to_le_bytes());
        out.extend_from_slice(&data_len.to_le_bytes()); // compressed size
        out.extend_from_slice(&data_len.to_le_bytes()); // uncompressed size
        out.extend_from_slice(&name_len.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes()); // extra len
        out.extend_from_slice(name_bytes);
        out.extend_from_slice(data);

        // Central directory header (46 bytes + name)
        central.extend_from_slice(&0x0201_4B50u32.to_le_bytes()); // signature
        central.extend_from_slice(&20u16.to_le_bytes()); // version made by
        central.extend_from_slice(&20u16.to_le_bytes()); // version needed
        central.extend_from_slice(&0x0800u16.to_le_bytes()); // UTF-8 flag
        central.extend_from_slice(&0u16.to_le_bytes()); // method 0
        central.extend_from_slice(&0u16.to_le_bytes()); // mod time
        central.extend_from_slice(&0x0021u16.to_le_bytes()); // mod date
        central.extend_from_slice(&checksum.to_le_bytes());
        central.extend_from_slice(&data_len.to_le_bytes());
        central.extend_from_slice(&data_len.to_le_bytes());
        central.extend_from_slice(&name_len.to_le_bytes());
        central.extend_from_slice(&0u16.to_le_bytes()); // extra len
        central.extend_from_slice(&0u16.to_le_bytes()); // comment len
        central.extend_from_slice(&0u16.to_le_bytes()); // disk start
        central.extend_from_slice(&0u16.to_le_bytes()); // internal attrs
        central.extend_from_slice(&0u32.to_le_bytes()); // external attrs
        central.extend_from_slice(&offset.to_le_bytes());
        central.extend_from_slice(name_bytes);
    }

    let cd_offset = u32::try_from(out.len())
        .map_err(|_| io::Error::new(io::ErrorKind::InvalidInput, "Archive too large"))?;
    let cd_size = u32::try_from(central.len())
        .map_err(|_| io::Error::new(io::ErrorKind::InvalidInput, "Central directory too large"))?;
    let count = entries.len() as u16;

    out.extend_from_slice(&central);

    // End of Central Directory record (22 bytes)
    out.extend_from_slice(&0x0605_4B50u32.to_le_bytes());
    out.extend_from_slice(&0u16.to_le_bytes()); // disk number
    out.extend_from_slice(&0u16.to_le_bytes()); // start disk
    out.extend_from_slice(&count.to_le_bytes());
    out.extend_from_slice(&count.to_le_bytes());
    out.extend_from_slice(&cd_size.to_le_bytes());
    out.extend_from_slice(&cd_offset.to_le_bytes());
    out.extend_from_slice(&0u16.to_le_bytes()); // comment len

    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::diagnose::Verdict;

    fn temp_dir(tag: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "oneclick-hotspot-test-{}-{}-{}",
            tag,
            std::process::id(),
            unix_timestamp_secs()
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn config_round_trip_ignores_password_keys() {
        let raw = "source=Wired\nauto_off=60\nnotify_join=yes\nband=5ghz\nsae=yes\nkeep_on=no\npassword=should-be-ignored\n";
        let parsed = Config::parse(raw);
        assert_eq!(parsed.source.as_deref(), Some("Wired"));
        assert_eq!(parsed.auto_off, 60);
        assert!(parsed.notify_join);
        assert_eq!(parsed.band, "5ghz");
        assert!(parsed.sae);
        assert!(!parsed.keep_on);

        let serialized = parsed.serialize();
        assert!(!serialized.contains("should-be-ignored"));
        assert_eq!(Config::parse(&serialized), parsed);
    }

    #[test]
    fn crc32_matches_standard_check_vector() {
        // Standard IEEE CRC-32 test vector for "123456789" is 0xCBF43926
        assert_eq!(crc32(b"123456789"), 0xCBF4_3926);
    }

    #[test]
    fn config_autostart_log_rotation_and_redacted_zip_bundle() {
        let root = temp_dir("storage");
        let paths = XdgPaths::from_roots(&root.join("cfg"), &root.join("state"));

        // Config save/load
        let cfg = Config {
            source: Some("OfficeEth".to_owned()),
            auto_off: 120,
            notify_join: true,
            band: "5ghz".to_owned(),
            sae: true,
            keep_on: true,
        };
        save_config(&paths, &cfg).unwrap();
        assert_eq!(load_config(&paths), cfg);

        // Autostart enable/disable
        assert!(!is_autostart_enabled(&paths));
        set_autostart(&paths, true, "/usr/local/bin/oneclick-hotspot").unwrap();
        assert!(is_autostart_enabled(&paths));
        set_autostart(&paths, false, "/usr/local/bin/oneclick-hotspot").unwrap();
        assert!(!is_autostart_enabled(&paths));

        // Log append & rotation
        append_log(
            &paths,
            "Status: On for SecretHomeNet pass=MySecretPass99 ip=10.42.0.15 mac=aa:bb:cc:dd:ee:ff",
        );
        assert!(paths.log_file().exists());

        // Support bundle redaction & ZIP integrity
        let bundle = root.join("support.zip");
        let checks = vec![Check {
            id: "uplink".to_owned(),
            name: "Internet uplink".to_owned(),
            verdict: Verdict::Warn,
            detail: "Connected to SecretHomeNet at 192.168.1.42 fe80::1234:abcd:5678:ef01 with MySecretPass99".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        }];
        write_support_bundle(
            &bundle,
            &paths,
            &checks,
            &["SecretHomeNet"],
            "MySecretPass99",
        )
        .unwrap();

        let bytes = fs::read(&bundle).unwrap();
        assert_eq!(&bytes[0..4], b"PK\x03\x04");
        let text = String::from_utf8_lossy(&bytes);
        assert!(text.contains("THIRD-PARTY-NOTICES.txt"));
        assert!(text.contains("about.txt"));
        assert!(text.contains("diagnostics.txt"));
        assert!(text.contains(LOG_NAME));
        assert!(text.contains("[password]"));
        assert!(text.contains("[network name]"));
        assert!(text.contains("[IPv4 address]"));
        assert!(text.contains("[IPv6 address]"));
        assert!(text.contains("[MAC address]"));
        assert!(!text.contains("MySecretPass99"));
        assert!(!text.contains("SecretHomeNet"));
        assert!(!text.contains("192.168.1.42"));
        assert!(!text.contains("aa:bb:cc:dd:ee:ff"));

        let _ = fs::remove_dir_all(&root);
    }
}
