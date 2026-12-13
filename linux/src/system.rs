use crate::cli;
use crate::platform::{Client, Network, Sensitive, Source, wipe};
use hotspot_core::{WifiBand, band_of_khz, cidr_overlaps_gateway, sanitize_display_name};
use std::collections::{HashMap, HashSet};
use std::fmt;
use std::io;

pub const HOTSPOT_PROFILE: &str = "OneClickHotspot";
pub const DEFAULT_GATEWAY: &str = "10.42.0.1";

/// Normalizes a MAC address (17-char `:` or `-`, 14-char `.`, or 12-char bare hex)
/// into canonical uppercase colon-separated form `AA:BB:CC:DD:EE:FF`.
pub fn canonical_mac(raw: &str) -> Option<String> {
    let trimmed = raw.trim();
    let (group, sep) = match trimmed.len() {
        12 => (12usize, None),
        14 => (4usize, Some(b'.')),
        17 => {
            let s = trimmed.as_bytes()[2];
            if s != b':' && s != b'-' {
                return None;
            }
            (2usize, Some(s))
        }
        _ => return None,
    };
    let bytes = trimmed.as_bytes();
    let mut hex = [0u8; 12];
    let mut pos = 0usize;
    for (i, slot) in hex.iter_mut().enumerate() {
        if let Some(expected_sep) = sep
            && i > 0
            && i % group == 0
        {
            if *bytes.get(pos)? != expected_sep {
                return None;
            }
            pos += 1;
        }
        let ch = *bytes.get(pos)?;
        if !ch.is_ascii_hexdigit() {
            return None;
        }
        *slot = ch.to_ascii_uppercase();
        pos += 1;
    }
    if pos != bytes.len() {
        return None;
    }
    let mut out = String::with_capacity(17);
    for (i, pair) in hex.as_chunks::<2>().0.iter().enumerate() {
        if i > 0 {
            out.push(':');
        }
        out.push(pair[0] as char);
        out.push(pair[1] as char);
    }
    Some(out)
}

/// Splits a single `nmcli -t` (terse) line on unescaped `:` separators,
/// unescaping `\:` and `\\`.
pub fn split_nmcli_terse(line: &str) -> Vec<String> {
    let mut fields = Vec::new();
    let mut cur = String::new();
    let mut chars = line.chars();
    while let Some(c) = chars.next() {
        if c == '\\' {
            match chars.next() {
                Some(next) => cur.push(next),
                None => cur.push('\\'),
            }
        } else if c == ':' {
            fields.push(std::mem::take(&mut cur));
        } else {
            cur.push(c);
        }
    }
    fields.push(cur);
    fields
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct NmDevice {
    pub device: String,
    pub dev_type: String,
    pub state: String,
    pub connection: String,
}

/// Parses `nmcli -t -f DEVICE,TYPE,STATE,CONNECTION device status`.
pub fn parse_nmcli_devices(output: &str) -> Vec<NmDevice> {
    let mut devices = Vec::new();
    for line in output.lines() {
        let line = line.trim_end_matches('\r');
        if line.is_empty() {
            continue;
        }
        let cols = split_nmcli_terse(line);
        if cols.len() < 4 {
            continue;
        }
        devices.push(NmDevice {
            device: cols[0].clone(),
            dev_type: cols[1].clone(),
            state: cols[2].clone(),
            connection: cols[3].clone(),
        });
    }
    devices
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct NmActiveConn {
    pub name: String,
    pub uuid: String,
    pub conn_type: String,
    pub device: String,
    pub default: bool,
}

/// Parses `nmcli -t -f NAME,UUID,TYPE,DEVICE,DEFAULT connection show --active`.
pub fn parse_nmcli_active_connections(output: &str) -> Vec<NmActiveConn> {
    let mut conns = Vec::new();
    for line in output.lines() {
        let line = line.trim_end_matches('\r');
        if line.is_empty() {
            continue;
        }
        let cols = split_nmcli_terse(line);
        if cols.len() < 5 {
            continue;
        }
        conns.push(NmActiveConn {
            name: cols[0].clone(),
            uuid: cols[1].clone(),
            conn_type: cols[2].clone(),
            device: cols[3].clone(),
            default: cols[4].eq_ignore_ascii_case("yes"),
        });
    }
    conns
}

/// Parses `nmcli -t -f GENERAL.METERED device show <dev>`.
pub fn parse_nmcli_metered(output: &str) -> bool {
    for line in output.lines() {
        let line = line.trim();
        if line.is_empty() {
            continue;
        }
        let value = line
            .split_once(':')
            .map_or(line, |(_, v)| v)
            .trim()
            .to_ascii_lowercase();
        if value == "yes" || value.starts_with("yes ") || value.starts_with("yes(") {
            return true;
        }
    }
    false
}

/// Parses `nmcli -t -s -f 802-11-wireless.ssid,802-11-wireless.band,802-11-wireless-security.key-mgmt,802-11-wireless-security.psk connection show <profile>`.
pub fn parse_nmcli_hotspot_profile(output: &str) -> Option<Network> {
    let mut ssid = None;
    let mut band = String::from("auto");
    let mut sae = false;
    let mut pass = Sensitive::default();
    let mut has_pass = false;

    for line in output.lines() {
        let line = line.trim_end_matches('\r');
        if line.is_empty() {
            continue;
        }
        let cols = split_nmcli_terse(line);
        if cols.len() < 2 {
            continue;
        }
        let key = cols[0].trim();
        let val = cols[1..].join(":");
        match key {
            "802-11-wireless.ssid" => {
                if !val.is_empty() {
                    ssid = Some(val);
                }
            }
            "802-11-wireless.band" => {
                let norm = match val.trim() {
                    "a" => "5ghz",
                    "bg" => "2.4ghz",
                    "" => "auto",
                    other => other,
                };
                band = norm.to_owned();
            }
            "802-11-wireless-security.key-mgmt" => {
                sae = val.trim().eq_ignore_ascii_case("sae");
            }
            "802-11-wireless-security.psk" => {
                pass = Sensitive::from(val);
                has_pass = true;
            }
            _ => {}
        }
    }

    let ssid = ssid?;
    if !has_pass {
        return None;
    }
    Some(Network {
        ssid,
        pass,
        sae,
        band,
    })
}

/// Builds candidate uplink `Source` entries from `nmcli` device and active connection outputs,
/// excluding loopback and the active hotspot profile itself.
pub fn parse_nmcli_sources(
    devices_out: &str,
    active_out: &str,
    metered_by_dev: &HashMap<String, bool>,
    hotspot_profile: &str,
) -> Vec<Source> {
    let devices = parse_nmcli_devices(devices_out);
    let active = parse_nmcli_active_connections(active_out);
    let mut dev_map: HashMap<&str, &NmDevice> = HashMap::new();
    for d in &devices {
        dev_map.insert(d.device.as_str(), d);
    }

    let mut sources = Vec::new();
    for conn in &active {
        if conn.name == hotspot_profile
            || conn.device.is_empty()
            || conn.device == "--"
            || conn.conn_type == "loopback"
            || conn.conn_type == "bridge"
        {
            continue;
        }
        let dev = dev_map.get(conn.device.as_str());
        let dev_type = dev.map_or(conn.conn_type.as_str(), |d| d.dev_type.as_str());
        let physical = matches!(
            dev_type,
            "ethernet" | "802-3-ethernet" | "wifi" | "802-11-wireless" | "gsm" | "cdma" | "wwan"
        );
        let online = dev.is_none_or(|d| {
            d.state.eq_ignore_ascii_case("connected")
                || d.state.to_ascii_lowercase().starts_with("connected (")
        });
        let metered = metered_by_dev.get(&conn.device).copied().unwrap_or(false);
        sources.push(Source {
            id: conn.name.clone(),
            device: conn.device.clone(),
            physical,
            default: conn.default,
            metered,
            online,
        });
    }
    sources
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct WifiCapabilities {
    pub supports_ap: bool,
    pub concurrent_sta_ap: bool,
    pub supports_5ghz: bool,
    pub supports_6ghz: bool,
    pub supports_sae: bool,
}

/// Returns true when an `iw phy` frequency line carries a parenthesized regulatory
/// flag that disqualifies the channel from AP operation (`disabled`, `no IR`, or
/// `radar detection`, case-insensitive).
fn iw_freq_line_unusable_for_ap(line: &str) -> bool {
    let mut rest = line;
    while let Some(open) = rest.find('(') {
        let after = &rest[open + 1..];
        let Some(close) = after.find(')') else {
            break;
        };
        let group = after[..close].to_ascii_lowercase();
        for tag in group.split(',') {
            let t = tag.trim();
            if t == "disabled" || t == "no ir" || t == "radar detection" {
                return true;
            }
        }
        rest = &after[close + 1..];
    }
    false
}

/// Parses `iw phy` (or `iw list`) output to detect AP mode, simultaneous `managed` + `AP`
/// single-radio combinations (including wrapped continuation lines), 5 GHz / 6 GHz bands
/// (via `hotspot_core::band_of_khz`), and SAE.
pub fn parse_iw_phy(output: &str) -> WifiCapabilities {
    let mut caps = WifiCapabilities::default();
    let mut section = "";
    let mut pending_combo = String::new();

    let flush_combo = |buf: &mut String, caps: &mut WifiCapabilities| {
        if !buf.is_empty() {
            if combo_supports_sta_and_ap(buf) {
                caps.concurrent_sta_ap = true;
            }
            buf.clear();
        }
    };

    for raw_line in output.lines() {
        let trimmed = raw_line.trim();
        if trimmed.is_empty() {
            flush_combo(&mut pending_combo, &mut caps);
            continue;
        }
        if trimmed.starts_with("Supported interface modes:") {
            flush_combo(&mut pending_combo, &mut caps);
            section = "modes";
            continue;
        }
        if trimmed.starts_with("valid interface combinations:") {
            flush_combo(&mut pending_combo, &mut caps);
            section = "combos";
            continue;
        }
        if trimmed.starts_with("Frequencies:") {
            flush_combo(&mut pending_combo, &mut caps);
            section = "freqs";
            continue;
        }
        if trimmed.starts_with("Supported Ciphers:")
            || trimmed.starts_with("Supported extended features:")
            || trimmed.starts_with("Supported TX frame types:")
            || trimmed.starts_with("Supported RX frame types:")
            || trimmed.starts_with("Band ")
            || trimmed.starts_with("Wiphy ")
        {
            flush_combo(&mut pending_combo, &mut caps);
            if trimmed.contains("SAE") {
                caps.supports_sae = true;
            }
            section = if trimmed.starts_with("Supported extended features:") {
                "ext"
            } else {
                ""
            };
            continue;
        }

        match section {
            "modes" => {
                if let Some(mode) = trimmed.strip_prefix('*') {
                    if mode.trim() == "AP" {
                        caps.supports_ap = true;
                    }
                } else {
                    section = "";
                }
            }
            "combos" => {
                if let Some(combo) = trimmed.strip_prefix('*') {
                    flush_combo(&mut pending_combo, &mut caps);
                    pending_combo.push_str(combo.trim());
                } else if !pending_combo.is_empty()
                    && (trimmed.starts_with("total")
                        || trimmed.starts_with("#{")
                        || trimmed.starts_with("#channels")
                        || trimmed.starts_with("radar"))
                {
                    pending_combo.push(' ');
                    pending_combo.push_str(trimmed);
                } else {
                    flush_combo(&mut pending_combo, &mut caps);
                    section = "";
                }
            }
            "freqs" => {
                if let Some(freq_part) = trimmed.strip_prefix('*') {
                    if iw_freq_line_unusable_for_ap(trimmed) {
                        // A disabled, no-IR, or DFS radar channel does not guarantee usable AP band.
                        continue;
                    }
                    if let Some(mhz_str) = freq_part.split_whitespace().next()
                        && let Ok(mhz) = mhz_str.parse::<f64>()
                        && mhz > 0.0
                    {
                        let khz = (mhz * 1000.0).round() as u32;
                        match band_of_khz(khz) {
                            WifiBand::Band5 => caps.supports_5ghz = true,
                            WifiBand::Band6 => caps.supports_6ghz = true,
                            WifiBand::Band24 | WifiBand::Unknown => {}
                        }
                    }
                } else {
                    section = "";
                }
            }
            "ext" => {
                if trimmed.contains("SAE") || trimmed.contains("WPA3") {
                    caps.supports_sae = true;
                }
            }
            _ => {
                if trimmed.contains("SAE_OFFLOAD") || trimmed.contains("SAE") {
                    caps.supports_sae = true;
                }
            }
        }
    }
    flush_combo(&mut pending_combo, &mut caps);

    caps
}

/// Evaluates one `iw phy` combination line, e.g.:
/// `#{ managed } <= 1, #{ AP, P2P-GO } <= 1, total <= 2, #channels <= 1`
/// or `#{ managed, AP } <= 2, total <= 2, #channels <= 1`.
fn combo_supports_sta_and_ap(combo: &str) -> bool {
    let mut managed_limit: u32 = 0;
    let mut ap_limit: u32 = 0;
    let mut shared_group_limit: u32 = 0;
    let mut total_limit: Option<u32> = None;

    let mut rest = combo;
    while let Some(start) = rest.find("#{") {
        let after = &rest[start + 2..];
        let Some(end) = after.find('}') else {
            break;
        };
        let modes_str = &after[..end];
        let after_brace = &after[end + 1..];
        let limit = parse_le_number(after_brace).unwrap_or(1);

        let mut has_managed = false;
        let mut has_ap = false;
        for token in modes_str.split(',') {
            let m = token.trim();
            if m == "managed" {
                has_managed = true;
            } else if m == "AP" {
                has_ap = true;
            }
        }
        if has_managed && has_ap {
            shared_group_limit = shared_group_limit.max(limit);
        } else {
            if has_managed {
                managed_limit = managed_limit.max(limit);
            }
            if has_ap {
                ap_limit = ap_limit.max(limit);
            }
        }
        rest = after_brace;
    }

    if let Some(pos) = combo.find("total") {
        total_limit = parse_le_number(&combo[pos + 5..]);
    }

    let group_ok = shared_group_limit >= 2 || (managed_limit >= 1 && ap_limit >= 1);
    let total_ok = total_limit.is_none_or(|t| t >= 2);
    group_ok && total_ok
}

fn parse_le_number(s: &str) -> Option<u32> {
    let idx = s.find("<=")?;
    let num_part = s[idx + 2..].trim_start();
    let digits: String = num_part
        .chars()
        .take_while(|c| c.is_ascii_digit())
        .collect();
    digits.parse::<u32>().ok()
}

/// Parses `iw dev <iface> station dump` into canonical MAC addresses.
pub fn parse_iw_station_dump(output: &str) -> Vec<String> {
    let mut macs = Vec::new();
    let mut seen = HashSet::new();
    for line in output.lines() {
        let trimmed = line.trim();
        if let Some(rest) = trimmed.strip_prefix("Station ")
            && let Some(raw_mac) = rest.split_whitespace().next()
            && let Some(mac) = canonical_mac(raw_mac)
            && seen.insert(mac.clone())
        {
            macs.push(mac);
        }
    }
    macs
}

/// Parses `ip -4 neigh show dev <iface>` into a map of canonical MAC -> IPv4 address.
pub fn parse_ip_neigh(output: &str) -> HashMap<String, String> {
    let mut map = HashMap::new();
    for line in output.lines() {
        let tokens: Vec<&str> = line.split_whitespace().collect();
        if tokens.is_empty() {
            continue;
        }
        let ip = tokens[0];
        if ip.parse::<std::net::Ipv4Addr>().is_err() {
            continue;
        }
        // Skip explicitly failed entries.
        if tokens
            .last()
            .is_some_and(|s| s.eq_ignore_ascii_case("FAILED"))
        {
            continue;
        }
        if let Some(ll_idx) = tokens.iter().position(|&t| t == "lladdr")
            && let Some(raw_mac) = tokens.get(ll_idx + 1)
            && let Some(mac) = canonical_mac(raw_mac)
        {
            map.insert(mac, ip.to_owned());
        }
    }
    map
}

/// Parses NetworkManager dnsmasq lease file (`/var/lib/NetworkManager/dnsmasq-*.leases`).
/// Each line: `<expiry> <mac> <ip> <hostname> <client-id>`.
/// Hostnames are sanitized via `hotspot_core::sanitize_display_name`.
pub fn parse_dnsmasq_leases(content: &str) -> HashMap<String, (String, String)> {
    let mut map = HashMap::new();
    for line in content.lines() {
        let parts: Vec<&str> = line.split_whitespace().collect();
        if parts.len() < 4 {
            continue;
        }
        let Some(mac) = canonical_mac(parts[1]) else {
            continue;
        };
        let ip = parts[2];
        if ip.parse::<std::net::Ipv4Addr>().is_err() {
            continue;
        }
        let raw_name = if parts[3] == "*" { "" } else { parts[3] };
        let name = sanitize_display_name(raw_name);
        map.insert(mac, (ip.to_owned(), name));
    }
    map
}

/// Merges associated Wi-Fi stations with IP neighbor entries and dnsmasq leases.
pub fn merge_clients(
    station_macs: &[String],
    neigh: &HashMap<String, String>,
    leases: &HashMap<String, (String, String)>,
) -> Vec<Client> {
    let mut out = Vec::with_capacity(station_macs.len());
    for mac in station_macs {
        let (lease_ip, lease_name) = leases
            .get(mac)
            .map(|(ip, name)| (ip.clone(), name.clone()))
            .unwrap_or_default();
        let address = if !lease_ip.is_empty() {
            lease_ip
        } else {
            neigh.get(mac).cloned().unwrap_or_default()
        };
        out.push(Client {
            mac: mac.clone(),
            name: sanitize_display_name(&lease_name),
            address,
        });
    }
    out
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct RfkillStatus {
    pub wifi_present: bool,
    pub soft_blocked: bool,
    pub hard_blocked: bool,
}

/// Parses `(type, soft, hard)` triples read from `/sys/class/rfkill/rfkill*/{type,soft,hard}`.
pub fn parse_rfkill_entries(entries: &[(&str, &str, &str)]) -> RfkillStatus {
    let mut status = RfkillStatus::default();
    for (kind, soft, hard) in entries {
        if kind.trim().eq_ignore_ascii_case("wlan") {
            status.wifi_present = true;
            if soft.trim() == "1" {
                status.soft_blocked = true;
            }
            if hard.trim() == "1" {
                status.hard_blocked = true;
            }
        }
    }
    status
}

/// Parses `iw dev <iface> get power_save` output.
pub fn parse_iw_power_save(output: &str) -> Option<bool> {
    for line in output.lines() {
        let lower = line.trim().to_ascii_lowercase();
        if let Some(rest) = lower.strip_prefix("power save:") {
            return match rest.trim() {
                "on" => Some(true),
                "off" => Some(false),
                _ => None,
            };
        }
    }
    None
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct RouteAnalysis {
    pub vpn_interfaces: Vec<String>,
    pub vpn_default_or_split: bool,
    pub gateway_overlap_cidrs: Vec<String>,
}

fn is_vpn_interface(iface: &str) -> bool {
    const PREFIXES: [&str; 9] = [
        "wg",
        "tun",
        "tap",
        "tailscale",
        "proton",
        "nordlynx",
        "mullvad",
        "zt",
        "ppp",
    ];
    let lower = iface.to_ascii_lowercase();
    PREFIXES.iter().any(|p| lower.starts_with(p))
}

/// Parses `ip -4 route show` to detect VPN interfaces, default/split-default VPN routing,
/// and non-hotspot routes whose CIDR overlaps `gateway` (e.g., `10.42.0.1`) using
/// `hotspot_core::cidr_overlaps_gateway`.
pub fn parse_ip_routes(output: &str, gateway: &str, ap_iface: Option<&str>) -> RouteAnalysis {
    let mut analysis = RouteAnalysis::default();
    let mut seen_vpn = HashSet::new();
    let mut seen_overlap = HashSet::new();

    for line in output.lines() {
        let tokens: Vec<&str> = line.split_whitespace().collect();
        if tokens.is_empty() {
            continue;
        }
        let dest = tokens[0];
        let dev = tokens
            .iter()
            .position(|&t| t == "dev")
            .and_then(|i| tokens.get(i + 1).copied());

        if let Some(iface) = dev {
            if is_vpn_interface(iface) {
                if seen_vpn.insert(iface.to_owned()) {
                    analysis.vpn_interfaces.push(iface.to_owned());
                }
                if matches!(dest, "default" | "0.0.0.0/0" | "0.0.0.0/1" | "128.0.0.0/1") {
                    analysis.vpn_default_or_split = true;
                }
            }
            if ap_iface.is_some_and(|ap| ap == iface) {
                // The hotspot's own AP route is expected to be on the gateway subnet.
                continue;
            }
        }

        if dest.contains('/')
            && !matches!(dest, "0.0.0.0/0" | "0.0.0.0/1" | "128.0.0.0/1")
            && cidr_overlaps_gateway(dest, gateway) == Ok(true)
            && seen_overlap.insert(dest.to_owned())
        {
            analysis.gateway_overlap_cidrs.push(dest.to_owned());
        }
    }

    analysis
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum FirewallBackend {
    #[default]
    None,
    Ufw,
    Firewalld,
    Nftables,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct FirewallStatus {
    pub backend: FirewallBackend,
    pub active: bool,
    pub allows_dhcp: Option<bool>,
    pub allows_dns: Option<bool>,
    pub allows_forward: Option<bool>,
}

/// Parses `ufw status verbose`.
pub fn parse_ufw_status(output: &str) -> FirewallStatus {
    let lower = output.to_ascii_lowercase();
    if lower.contains("status: inactive") || !lower.contains("status: active") {
        return FirewallStatus {
            backend: FirewallBackend::Ufw,
            active: false,
            allows_dhcp: Some(true),
            allows_dns: Some(true),
            allows_forward: Some(true),
        };
    }

    let mut default_in_allow = false;
    let mut default_routed_allow = false;
    let mut rule_dhcp = false;
    let mut rule_dns = false;
    let mut rule_forward = false;

    for line in lower.lines() {
        let trimmed = line.trim();
        if trimmed.starts_with("default:") {
            if trimmed.contains("allow (incoming)") {
                default_in_allow = true;
            }
            if trimmed.contains("allow (routed)") {
                default_routed_allow = true;
            }
            continue;
        }
        let tokens: Vec<&str> = trimmed.split_whitespace().collect();
        let Some(allow_idx) = tokens.iter().position(|&t| t == "allow") else {
            continue;
        };
        let dir = tokens.get(allow_idx + 1).copied();
        if dir == Some("fwd") {
            rule_forward = true;
            continue;
        }
        if dir == Some("out") {
            continue;
        }
        for &tok in &tokens[..allow_idx] {
            if matches!(tok, "67" | "67/udp" | "67/any" | "bootps" | "bootps/udp") {
                rule_dhcp = true;
            }
            if matches!(
                tok,
                "53" | "53/udp" | "53/tcp" | "53/any" | "domain" | "domain/udp" | "domain/tcp"
            ) {
                rule_dns = true;
            }
        }
    }

    FirewallStatus {
        backend: FirewallBackend::Ufw,
        active: true,
        allows_dhcp: Some(default_in_allow || rule_dhcp),
        allows_dns: Some(default_in_allow || rule_dns),
        allows_forward: Some(default_routed_allow || rule_forward),
    }
}

/// Parses `firewall-cmd --state` and `firewall-cmd --list-all` (for the active zone).
pub fn parse_firewalld_status(state_out: &str, zone_out: &str) -> FirewallStatus {
    if !state_out.trim().eq_ignore_ascii_case("running") {
        return FirewallStatus {
            backend: FirewallBackend::Firewalld,
            active: false,
            allows_dhcp: Some(true),
            allows_dns: Some(true),
            allows_forward: Some(true),
        };
    }
    let lower = zone_out.to_ascii_lowercase();
    let trusted = lower.contains("target: accept") || lower.starts_with("trusted");
    let has_token = |needle: &str| lower.split_whitespace().any(|t| t == needle);
    let allows_dhcp = trusted || has_token("dhcp") || has_token("67/udp");
    let allows_dns = trusted || has_token("dns") || has_token("53/udp") || has_token("53/tcp");
    let allows_forward =
        trusted || lower.contains("masquerade: yes") || lower.contains("forward: yes");

    FirewallStatus {
        backend: FirewallBackend::Firewalld,
        active: true,
        allows_dhcp: Some(allows_dhcp),
        allows_dns: Some(allows_dns),
        allows_forward: Some(allows_forward),
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum NftHook {
    Input,
    Forward,
    Other,
}

#[derive(Debug, Default)]
struct NftChain {
    hook: Option<NftHook>,
    policy_drop: bool,
    rules: Vec<String>,
}

fn extract_nft_chain_bodies(output: &str) -> Vec<String> {
    let mut bodies = Vec::new();
    let mut depth: usize = 0;
    let mut active_chain_depth: Option<usize> = None;
    let mut header_buf = String::new();
    let mut chain_body = String::new();
    let mut in_quote = false;
    let mut escaped = false;
    let mut in_comment = false;

    for ch in output.chars() {
        if in_comment {
            if ch == '\n' {
                in_comment = false;
                if active_chain_depth.is_some() {
                    chain_body.push('\n');
                } else {
                    header_buf.clear();
                }
            }
            continue;
        }
        if in_quote {
            if active_chain_depth.is_some() {
                chain_body.push(ch);
            } else {
                header_buf.push(ch);
            }
            if escaped {
                escaped = false;
            } else if ch == '\\' {
                escaped = true;
            } else if ch == '"' {
                in_quote = false;
            }
            continue;
        }
        match ch {
            '#' => {
                in_comment = true;
            }
            '"' => {
                in_quote = true;
                if active_chain_depth.is_some() {
                    chain_body.push(ch);
                } else {
                    header_buf.push(ch);
                }
            }
            '{' => {
                if active_chain_depth.is_none()
                    && header_buf
                        .split_whitespace()
                        .next()
                        .is_some_and(|w| w.eq_ignore_ascii_case("chain"))
                {
                    depth += 1;
                    active_chain_depth = Some(depth);
                    chain_body.clear();
                    header_buf.clear();
                } else {
                    depth += 1;
                    if active_chain_depth.is_some() {
                        chain_body.push('{');
                    } else {
                        header_buf.clear();
                    }
                }
            }
            '}' => {
                if active_chain_depth == Some(depth) {
                    bodies.push(std::mem::take(&mut chain_body));
                    active_chain_depth = None;
                    depth = depth.saturating_sub(1);
                    header_buf.clear();
                } else {
                    depth = depth.saturating_sub(1);
                    if active_chain_depth.is_some() {
                        chain_body.push('}');
                    } else {
                        header_buf.clear();
                    }
                }
            }
            '\n' | ';' => {
                if active_chain_depth.is_some() {
                    chain_body.push(ch);
                } else {
                    header_buf.clear();
                }
            }
            _ => {
                if active_chain_depth.is_some() {
                    chain_body.push(ch);
                } else {
                    header_buf.push(ch);
                }
            }
        }
    }

    bodies
}

fn split_nft_chain_statements(body: &str) -> Vec<String> {
    let mut stmts = Vec::new();
    let mut cur = String::new();
    let mut rel_depth: usize = 0;
    let mut in_quote = false;
    let mut escaped = false;

    for ch in body.chars() {
        if in_quote {
            cur.push(ch);
            if escaped {
                escaped = false;
            } else if ch == '\\' {
                escaped = true;
            } else if ch == '"' {
                in_quote = false;
            }
            continue;
        }
        match ch {
            '"' => {
                in_quote = true;
                cur.push(ch);
            }
            '{' => {
                rel_depth += 1;
                cur.push(ch);
            }
            '}' => {
                rel_depth = rel_depth.saturating_sub(1);
                cur.push(ch);
            }
            '\n' | ';' if rel_depth == 0 => {
                let s = cur.trim();
                if !s.is_empty() {
                    stmts.push(s.to_ascii_lowercase());
                }
                cur.clear();
            }
            _ => cur.push(ch),
        }
    }
    let s = cur.trim();
    if !s.is_empty() {
        stmts.push(s.to_ascii_lowercase());
    }
    stmts
}

fn parse_nft_chain(body: &str) -> NftChain {
    let mut chain = NftChain::default();
    for stmt in split_nft_chain_statements(body) {
        let tokens: Vec<&str> = stmt.split_whitespace().collect();
        if tokens.is_empty() {
            continue;
        }
        let mut is_header_decl = false;
        if tokens[0] == "type"
            && let Some(hook_pos) = tokens.iter().position(|&t| t == "hook")
            && let Some(&hook_name) = tokens.get(hook_pos + 1)
        {
            chain.hook = Some(match hook_name {
                "input" => NftHook::Input,
                "forward" => NftHook::Forward,
                _ => NftHook::Other,
            });
            is_header_decl = true;
        }
        if let Some(pol_pos) = tokens.iter().position(|&t| t == "policy")
            && let Some(&pol_val) = tokens.get(pol_pos + 1)
        {
            if pol_val == "drop" {
                chain.policy_drop = true;
            } else if pol_val == "accept" {
                chain.policy_drop = false;
            }
            if tokens[0] == "policy" {
                is_header_decl = true;
            }
        }
        if !is_header_decl {
            chain.rules.push(stmt);
        }
    }
    chain
}

fn nft_rule_has_token(rule: &str, needle: &str) -> bool {
    rule.split_whitespace().any(|t| t == needle)
}

fn nft_rule_is_unconditional_drop(rule: &str) -> bool {
    let tokens: Vec<&str> = rule.split_whitespace().collect();
    let mut i = 0;
    while i < tokens.len() {
        match tokens[i] {
            "counter" => {
                i += 1;
                if i + 3 < tokens.len() && tokens[i] == "packets" && tokens[i + 2] == "bytes" {
                    i += 4;
                }
            }
            "drop" => return i + 1 == tokens.len(),
            "reject" => return true,
            _ => return false,
        }
    }
    false
}

fn nft_dport_matches(spec: &str, port: u16, service: &str) -> bool {
    for raw in spec.split([',', ' ', '\t']) {
        let tok = raw.trim().trim_matches('"');
        if tok.is_empty() {
            continue;
        }
        if tok == service || tok.parse::<u16>() == Ok(port) {
            return true;
        }
        if let Some((lo_s, hi_s)) = tok.split_once('-')
            && let (Ok(lo), Ok(hi)) = (lo_s.parse::<u16>(), hi_s.parse::<u16>())
            && (lo..=hi).contains(&port)
        {
            return true;
        }
    }
    false
}

fn nft_rule_allows_dport(rule: &str, port: u16, service: &str) -> bool {
    if !nft_rule_has_token(rule, "accept") {
        return false;
    }
    let bytes = rule.as_bytes();
    let mut search_from = 0;
    while let Some(rel) = rule[search_from..].find("dport") {
        let idx = search_from + rel;
        let end = idx + 5;
        let before_ok = idx == 0 || bytes[idx - 1].is_ascii_whitespace();
        let after_ok = bytes.get(end).is_some_and(|b| b.is_ascii_whitespace());
        search_from = end;
        if !before_ok || !after_ok {
            continue;
        }
        let after = rule[end..].trim_start();
        let spec = if let Some(inner) = after.strip_prefix('{') {
            match inner.find('}') {
                Some(close) => &inner[..close],
                None => inner,
            }
        } else {
            after.split_whitespace().next().unwrap_or("")
        };
        if nft_dport_matches(spec, port, service) {
            return true;
        }
    }
    false
}

/// Parses `nft list ruleset` output per chain block for drop policies vs DHCP/DNS/forward rules.
pub fn parse_nft_ruleset(output: &str) -> FirewallStatus {
    if output.trim().is_empty() {
        return FirewallStatus {
            backend: FirewallBackend::Nftables,
            active: false,
            allows_dhcp: Some(true),
            allows_dns: Some(true),
            allows_forward: Some(true),
        };
    }

    let chains: Vec<NftChain> = extract_nft_chain_bodies(output)
        .into_iter()
        .map(|body| parse_nft_chain(&body))
        .collect();

    let dropping_inputs: Vec<&NftChain> = chains
        .iter()
        .filter(|c| c.hook == Some(NftHook::Input) && c.policy_drop)
        .collect();
    let dropping_forwards: Vec<&NftChain> = chains
        .iter()
        .filter(|c| c.hook == Some(NftHook::Forward) && c.policy_drop)
        .collect();

    let input_drop = !dropping_inputs.is_empty();
    let forward_drop = !dropping_forwards.is_empty();
    let active = input_drop || forward_drop;
    if !active {
        return FirewallStatus {
            backend: FirewallBackend::Nftables,
            active: false,
            allows_dhcp: Some(true),
            allows_dns: Some(true),
            allows_forward: Some(true),
        };
    }

    let allows_dhcp = !input_drop
        || dropping_inputs.iter().all(|chain| {
            for rule in &chain.rules {
                if nft_rule_is_unconditional_drop(rule) {
                    return false;
                }
                if nft_rule_allows_dport(rule, 67, "bootps") {
                    return true;
                }
            }
            false
        });

    let allows_dns = !input_drop
        || dropping_inputs.iter().all(|chain| {
            for rule in &chain.rules {
                if nft_rule_is_unconditional_drop(rule) {
                    return false;
                }
                if nft_rule_allows_dport(rule, 53, "domain") {
                    return true;
                }
            }
            false
        });

    let allows_forward = !forward_drop || {
        let mut any_unconditional_drop = false;
        let mut all_have_accept = true;
        for chain in &dropping_forwards {
            let mut chain_accept = false;
            for rule in &chain.rules {
                if nft_rule_is_unconditional_drop(rule) {
                    any_unconditional_drop = true;
                    break;
                }
                if nft_rule_has_token(rule, "accept") {
                    chain_accept = true;
                }
            }
            if !chain_accept {
                all_have_accept = false;
            }
        }
        !any_unconditional_drop && all_have_accept
    };

    FirewallStatus {
        backend: FirewallBackend::Nftables,
        active: true,
        allows_dhcp: Some(allows_dhcp),
        allows_dns: Some(allows_dns),
        allows_forward: Some(allows_forward),
    }
}

/// Pure specification of a subprocess invocation, keeping secret material strictly out of `args`.
#[derive(Clone, PartialEq, Eq)]
pub struct CommandSpec {
    pub program: String,
    pub args: Vec<String>,
    pub env_overrides: Vec<(String, String)>,
    pub stdin_secret: Option<Sensitive>,
}

impl fmt::Debug for CommandSpec {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("CommandSpec")
            .field("program", &self.program)
            .field("args", &self.args)
            .field("env_overrides", &self.env_overrides)
            .field(
                "stdin_secret",
                &self.stdin_secret.as_ref().map(|_| "[redacted]"),
            )
            .finish()
    }
}

fn validate_safe_token(value: &str, label: &str) -> io::Result<()> {
    if value.is_empty()
        || value.len() > 64
        || value
            .chars()
            .any(|c| c.is_control() || matches!(c, '/' | '\\' | '\0'))
    {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            format!("Invalid {label}"),
        ));
    }
    Ok(())
}

/// Builds the secret-safe `nmcli` command sequence to configure a NetworkManager AP profile.
/// SECURITY INVARIANT: The Wi-Fi passphrase NEVER appears in `args` (preventing `/proc/<pid>/cmdline`
/// exposure) and `NMCLI_HISTORY_FILE=/dev/null` disables `nmcli` history persistence.
pub fn build_nmcli_configure_commands(
    profile: &str,
    iface: &str,
    net: &Network,
    profile_exists: bool,
) -> io::Result<Vec<CommandSpec>> {
    validate_safe_token(profile, "profile name")?;
    validate_safe_token(iface, "interface name")?;
    net.validate()
        .map_err(|_| io::Error::new(io::ErrorKind::InvalidInput, "Invalid Wi-Fi credentials"))?;

    let nm_band = match net.band.as_str() {
        "5ghz" | "5" | "a" => Some("a"),
        "2.4ghz" | "24" | "bg" => Some("bg"),
        _ => None,
    };
    let key_mgmt = if net.sae { "sae" } else { "wpa-psk" };

    let mut commands = Vec::new();
    let isolated_env = vec![
        ("LC_ALL".to_owned(), "C".to_owned()),
        ("NMCLI_HISTORY_FILE".to_owned(), "/dev/null".to_owned()),
        ("HISTFILE".to_owned(), "/dev/null".to_owned()),
    ];

    if !profile_exists {
        commands.push(CommandSpec {
            program: "nmcli".to_owned(),
            args: vec![
                "connection".to_owned(),
                "add".to_owned(),
                "type".to_owned(),
                "wifi".to_owned(),
                "ifname".to_owned(),
                iface.to_owned(),
                "con-name".to_owned(),
                profile.to_owned(),
                "autoconnect".to_owned(),
                "no".to_owned(),
                "ssid".to_owned(),
                net.ssid.clone(),
            ],
            env_overrides: isolated_env.clone(),
            stdin_secret: None,
        });
    }

    let mut modify_args = vec![
        "connection".to_owned(),
        "modify".to_owned(),
        profile.to_owned(),
        "connection.interface-name".to_owned(),
        iface.to_owned(),
        "connection.autoconnect".to_owned(),
        "no".to_owned(),
        "802-11-wireless.ssid".to_owned(),
        net.ssid.clone(),
        "802-11-wireless.mode".to_owned(),
        "ap".to_owned(),
        "ipv4.method".to_owned(),
        "shared".to_owned(),
        "ipv6.method".to_owned(),
        "ignore".to_owned(),
        "802-11-wireless-security.key-mgmt".to_owned(),
        key_mgmt.to_owned(),
    ];
    if let Some(b) = nm_band {
        modify_args.push("802-11-wireless.band".to_owned());
        modify_args.push(b.to_owned());
    } else {
        modify_args.push("802-11-wireless.band".to_owned());
        modify_args.push(String::new());
    }

    commands.push(CommandSpec {
        program: "nmcli".to_owned(),
        args: modify_args,
        env_overrides: isolated_env.clone(),
        stdin_secret: None,
    });

    // Feed PSK solely over private stdin to `nmcli connection edit` with history disabled.
    let pass_str = net.pass.text()?;
    let mut script = Vec::with_capacity(64 + pass_str.len());
    script.extend_from_slice(b"set 802-11-wireless-security.psk ");
    script.extend_from_slice(pass_str.as_bytes());
    script.extend_from_slice(b"\nsave persistent\nquit\n");

    commands.push(CommandSpec {
        program: "nmcli".to_owned(),
        args: vec![
            "connection".to_owned(),
            "edit".to_owned(),
            profile.to_owned(),
        ],
        env_overrides: isolated_env,
        stdin_secret: Some(Sensitive(script)),
    });

    Ok(commands)
}

/// Builds the secret-safe `nmcli` command for reading back and verifying the hotspot profile.
pub fn build_nmcli_read_profile_command(profile: &str) -> io::Result<CommandSpec> {
    validate_safe_token(profile, "profile name")?;
    Ok(CommandSpec {
        program: "nmcli".to_owned(),
        args: vec![
            "-t".to_owned(),
            "-s".to_owned(),
            "-f".to_owned(),
            "802-11-wireless.ssid,802-11-wireless.band,802-11-wireless-security.key-mgmt,802-11-wireless-security.psk".to_owned(),
            "connection".to_owned(),
            "show".to_owned(),
            profile.to_owned(),
        ],
        env_overrides: vec![
            ("LC_ALL".to_owned(), "C".to_owned()),
            ("NMCLI_HISTORY_FILE".to_owned(), "/dev/null".to_owned()),
        ],
        stdin_secret: None,
    })
}

/// Returns true when a binary's owner UID and POSIX mode bits are safe to invoke
/// via Polkit (`pkexec`): root-owned (`uid == 0`) and neither group- nor world-writable.
pub fn is_safe_privileged_binary(uid: u32, mode: u32) -> bool {
    uid == 0 && (mode & 0o022) == 0
}

/// Builds a `pkexec` invocation for strictly allowlisted `--admin` repair verbs.
pub fn build_pkexec_admin_command(self_exe: &str, verbs: &[&str]) -> io::Result<CommandSpec> {
    if self_exe.is_empty() || self_exe.contains('\0') {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "Invalid executable path",
        ));
    }
    if !cli::valid_batch(verbs) {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "Invalid admin repair batch",
        ));
    }
    let mut args = Vec::with_capacity(verbs.len() + 2);
    args.push(self_exe.to_owned());
    args.push("--admin".to_owned());
    for verb in verbs {
        args.push((*verb).to_owned());
    }
    Ok(CommandSpec {
        program: "pkexec".to_owned(),
        args,
        env_overrides: vec![("LC_ALL".to_owned(), "C".to_owned())],
        stdin_secret: None,
    })
}

/// Executes an `--admin` repair verb batch with exact parity to `Admin.Execute`:
/// returns `-1` (without executing anything) if not root or batch is invalid,
/// otherwise returns a bitmask with bit `i` set for each verb that failed.
pub fn execute_admin_batch<T, F>(verbs: &[T], is_root: bool, mut apply: F) -> i32
where
    T: AsRef<str>,
    F: FnMut(&str) -> io::Result<()>,
{
    if !is_root || !cli::valid_batch(verbs) {
        return -1;
    }
    let mut failed_mask = 0i32;
    for (i, verb) in verbs.iter().enumerate() {
        if apply(verb.as_ref()).is_err() {
            failed_mask |= 1 << i;
        }
    }
    failed_mask
}

/// Fills a 16-byte buffer from a reader (e.g., `/dev/urandom`), wiping partial reads on error.
pub fn fill_random16_from_reader<R: io::Read>(
    reader: &mut R,
    block: &mut [u8; 16],
) -> io::Result<()> {
    if let Err(err) = reader.read_exact(block) {
        wipe(block);
        return Err(err);
    }
    Ok(())
}

#[cfg(target_os = "linux")]
mod linux_os {
    use super::*;
    use crate::desktop;
    use crate::diagnose::Facts;
    use crate::platform::{LinuxPlatform, Snapshot, State};
    use hotspot_core::probe_dns_gateway;
    use std::fs::{self, File};
    use std::io::Write;
    use std::path::Path;
    use std::process::{Command, Stdio};

    unsafe extern "C" {
        fn geteuid() -> u32;
    }

    pub fn current_euid() -> u32 {
        // SAFETY: `geteuid` is always safe to call and has no preconditions.
        unsafe { geteuid() }
    }

    pub fn is_effective_root() -> bool {
        current_euid() == 0
    }

    fn run_spec(spec: &CommandSpec) -> io::Result<(bool, Sensitive)> {
        let mut cmd = Command::new(&spec.program);
        cmd.args(&spec.args);
        cmd.env("LC_ALL", "C");
        for (k, v) in &spec.env_overrides {
            cmd.env(k, v);
        }
        cmd.stdout(Stdio::piped());
        cmd.stderr(Stdio::piped());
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
        let output = child.wait_with_output()?;
        let mut stderr = output.stderr;
        wipe(&mut stderr);
        Ok((output.status.success(), Sensitive(output.stdout)))
    }

    fn run_text(program: &str, args: &[&str]) -> io::Result<String> {
        let output = Command::new(program)
            .args(args)
            .env("LC_ALL", "C")
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .output()?;
        if !output.status.success() {
            return Err(io::Error::other(format!("{program} exited non-zero")));
        }
        Ok(String::from_utf8_lossy(&output.stdout).into_owned())
    }

    fn command_exists(binary: &str) -> bool {
        let path_var = std::env::var_os("PATH").unwrap_or_default();
        for dir in std::env::split_paths(&path_var) {
            if dir.join(binary).is_file() {
                return true;
            }
        }
        // Check standard sbin locations for non-root users too.
        for fallback in ["/usr/sbin", "/sbin", "/usr/bin", "/bin"] {
            if Path::new(fallback).join(binary).is_file() {
                return true;
            }
        }
        false
    }

    fn read_rfkill_sysfs() -> RfkillStatus {
        let mut entries: Vec<(String, String, String)> = Vec::new();
        if let Ok(dir) = fs::read_dir("/sys/class/rfkill") {
            for item in dir.flatten() {
                let p = item.path();
                let kind = fs::read_to_string(p.join("type")).unwrap_or_default();
                let soft = fs::read_to_string(p.join("soft")).unwrap_or_default();
                let hard = fs::read_to_string(p.join("hard")).unwrap_or_default();
                entries.push((kind, soft, hard));
            }
        }
        let refs: Vec<(&str, &str, &str)> = entries
            .iter()
            .map(|(k, s, h)| (k.as_str(), s.as_str(), h.as_str()))
            .collect();
        parse_rfkill_entries(&refs)
    }

    fn read_dnsmasq_leases(ap_iface: &str) -> HashMap<String, (String, String)> {
        let mut merged = HashMap::new();
        let specific = format!("/var/lib/NetworkManager/dnsmasq-{ap_iface}.leases");
        if let Ok(content) = fs::read_to_string(&specific) {
            merged.extend(parse_dnsmasq_leases(&content));
            return merged;
        }
        if let Ok(dir) = fs::read_dir("/var/lib/NetworkManager") {
            for item in dir.flatten() {
                let name = item.file_name();
                let name = name.to_string_lossy();
                if name.starts_with("dnsmasq-")
                    && name.ends_with(".leases")
                    && let Ok(content) = fs::read_to_string(item.path())
                {
                    merged.extend(parse_dnsmasq_leases(&content));
                }
            }
        }
        merged
    }

    fn detect_wifi_interface(devices: &[NmDevice]) -> Option<String> {
        devices
            .iter()
            .find(|d| d.dev_type == "wifi" && !d.device.is_empty() && d.device != "--")
            .map(|d| d.device.clone())
    }

    fn detect_firewall() -> FirewallStatus {
        if command_exists("ufw")
            && let Ok(out) = run_text("ufw", &["status", "verbose"])
        {
            return parse_ufw_status(&out);
        }
        if command_exists("firewall-cmd")
            && let Ok(state) = run_text("firewall-cmd", &["--state"])
        {
            let zone = run_text("firewall-cmd", &["--list-all"]).unwrap_or_default();
            return parse_firewalld_status(&state, &zone);
        }
        if command_exists("nft")
            && let Ok(rules) = run_text("nft", &["list", "ruleset"])
        {
            return parse_nft_ruleset(&rules);
        }
        FirewallStatus::default()
    }

    pub struct RealLinux {
        pub profile: String,
    }

    impl Default for RealLinux {
        fn default() -> Self {
            Self {
                profile: HOTSPOT_PROFILE.to_owned(),
            }
        }
    }

    impl RealLinux {
        fn wifi_interface(&self) -> io::Result<String> {
            let devices_out = run_text(
                "nmcli",
                &[
                    "-t",
                    "-f",
                    "DEVICE,TYPE,STATE,CONNECTION",
                    "device",
                    "status",
                ],
            )?;
            let devices = parse_nmcli_devices(&devices_out);
            detect_wifi_interface(&devices)
                .ok_or_else(|| io::Error::new(io::ErrorKind::NotFound, "No Wi-Fi adapter found"))
        }

        fn profile_exists(&self) -> bool {
            Command::new("nmcli")
                .args(["-t", "-f", "NAME", "connection", "show", &self.profile])
                .env("LC_ALL", "C")
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .status()
                .is_ok_and(|s| s.success())
        }
    }

    impl LinuxPlatform for RealLinux {
        fn snapshot(&mut self) -> io::Result<Snapshot> {
            let devices_out = run_text(
                "nmcli",
                &[
                    "-t",
                    "-f",
                    "DEVICE,TYPE,STATE,CONNECTION",
                    "device",
                    "status",
                ],
            )?;
            let active_out = run_text(
                "nmcli",
                &[
                    "-t",
                    "-f",
                    "NAME,UUID,TYPE,DEVICE,DEFAULT",
                    "connection",
                    "show",
                    "--active",
                ],
            )?;

            let devices = parse_nmcli_devices(&devices_out);
            let active = parse_nmcli_active_connections(&active_out);

            let mut metered_by_dev = HashMap::new();
            for conn in &active {
                if !conn.device.is_empty()
                    && conn.device != "--"
                    && !metered_by_dev.contains_key(&conn.device)
                {
                    let metered = run_text(
                        "nmcli",
                        &[
                            "-t",
                            "-f",
                            "GENERAL.METERED",
                            "device",
                            "show",
                            &conn.device,
                        ],
                    )
                    .map(|out| parse_nmcli_metered(&out))
                    .unwrap_or(false);
                    metered_by_dev.insert(conn.device.clone(), metered);
                }
            }

            let sources =
                parse_nmcli_sources(&devices_out, &active_out, &metered_by_dev, &self.profile);

            let active_hotspot = active.iter().find(|c| c.name == self.profile);
            let ap = active_hotspot
                .map(|c| c.device.clone())
                .or_else(|| detect_wifi_interface(&devices))
                .unwrap_or_default();

            let (state, clients) = if let Some(hs) = active_hotspot {
                let stations = run_text("iw", &["dev", &hs.device, "station", "dump"])
                    .map(|o| parse_iw_station_dump(&o))
                    .unwrap_or_default();
                let neigh = run_text("ip", &["-4", "neigh", "show", "dev", &hs.device])
                    .map(|o| parse_ip_neigh(&o))
                    .unwrap_or_default();
                let leases = read_dnsmasq_leases(&hs.device);
                (State::On, merge_clients(&stations, &neigh, &leases))
            } else {
                (State::Off, Vec::new())
            };

            Ok(Snapshot {
                state,
                clients,
                max_clients: 8,
                sources,
                ap,
                frequency_khz: None,
            })
        }

        fn network(&mut self) -> io::Result<Option<Network>> {
            if !self.profile_exists() {
                return Ok(None);
            }
            let spec = build_nmcli_read_profile_command(&self.profile)?;
            let (ok, stdout) = run_spec(&spec)?;
            if !ok {
                return Ok(None);
            }
            let text = stdout.text()?;
            Ok(parse_nmcli_hotspot_profile(text))
        }

        fn configure(&mut self, net: &Network) -> io::Result<()> {
            let iface = self.wifi_interface()?;
            let exists = self.profile_exists();
            let specs = build_nmcli_configure_commands(&self.profile, &iface, net, exists)?;
            for spec in &specs {
                let (ok, _out) = run_spec(spec)?;
                if !ok {
                    return Err(io::Error::other(
                        "NetworkManager could not save hotspot settings",
                    ));
                }
            }
            // Verify saved settings without putting secrets in argv.
            let read_back = self.network()?.ok_or_else(|| {
                io::Error::other("NetworkManager did not confirm saved hotspot settings")
            })?;
            if read_back.ssid != net.ssid || read_back.pass.as_bytes() != net.pass.as_bytes() {
                return Err(io::Error::other(
                    "Saved hotspot settings did not match requested credentials",
                ));
            }
            Ok(())
        }

        fn start(&mut self, _source: &Source) -> io::Result<()> {
            let iface = self.wifi_interface()?;
            if !self.profile_exists() {
                return Err(io::Error::new(
                    io::ErrorKind::NotFound,
                    "Hotspot profile is not configured yet. Save network settings first.",
                ));
            }
            let status = Command::new("nmcli")
                .args(["connection", "up", &self.profile, "ifname", &iface])
                .env("LC_ALL", "C")
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .status()?;
            if !status.success() {
                return Err(io::Error::other(
                    "NetworkManager could not start the hotspot",
                ));
            }
            Ok(())
        }

        fn stop(&mut self) -> io::Result<()> {
            let status = Command::new("nmcli")
                .args(["connection", "down", &self.profile])
                .env("LC_ALL", "C")
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .status()?;
            if !status.success() {
                return Err(io::Error::other(
                    "NetworkManager could not stop the hotspot",
                ));
            }
            Ok(())
        }

        fn facts(&mut self, snapshot: &Snapshot) -> Facts {
            let nm_installed = command_exists("nmcli");
            let nm_running = run_text("nmcli", &["-t", "-f", "RUNNING", "general"])
                .map(|o| o.trim().eq_ignore_ascii_case("running"))
                .unwrap_or(false);
            let dnsmasq_installed = command_exists("dnsmasq");
            let wifi_iface = if !snapshot.ap.is_empty() {
                Some(snapshot.ap.clone())
            } else {
                self.wifi_interface().ok()
            };
            let wifi_caps = run_text("iw", &["phy"])
                .map(|o| parse_iw_phy(&o))
                .unwrap_or_default();
            let rfkill = read_rfkill_sysfs();
            let power_save_on = wifi_iface.as_deref().and_then(|iface| {
                run_text("iw", &["dev", iface, "get", "power_save"])
                    .ok()
                    .and_then(|o| parse_iw_power_save(&o))
            });
            let routes = run_text("ip", &["-4", "route", "show"])
                .map(|o| parse_ip_routes(&o, DEFAULT_GATEWAY, wifi_iface.as_deref()))
                .unwrap_or_default();
            let firewall = detect_firewall();
            let hotspot_on = snapshot.state == State::On;
            let dns_probe = if hotspot_on {
                Some(probe_dns_gateway(DEFAULT_GATEWAY, 1500))
            } else {
                None
            };
            let saved = self.network().ok().flatten();

            Facts {
                nm_installed,
                nm_running,
                dnsmasq_installed,
                wifi_iface: wifi_iface.clone(),
                wifi_caps,
                rfkill,
                power_save_on,
                sources: snapshot.sources.clone(),
                hotspot_on,
                hotspot_ap_iface: if hotspot_on { wifi_iface } else { None },
                gateway_ip: DEFAULT_GATEWAY.to_owned(),
                routes,
                firewall,
                dns_probe,
                configured_band: saved
                    .as_ref()
                    .map_or_else(|| "auto".to_owned(), |n| n.band.clone()),
                configured_sae: saved.as_ref().is_some_and(|n| n.sae),
            }
        }

        fn random(&mut self, block: &mut [u8; 16]) -> io::Result<()> {
            let mut f = File::open("/dev/urandom")?;
            fill_random16_from_reader(&mut f, block)
        }

        fn notify(&mut self, count: usize) {
            desktop::send_join_notification(count);
        }

        fn run_admin(&mut self, verbs: &[&str]) -> io::Result<i32> {
            use std::os::unix::fs::MetadataExt;
            use std::path::Path;

            const PRIVILEGED_BIN_PATH: &str = "/usr/local/bin/oneclick-hotspot";
            const UNSAFE_BIN_MSG: &str = "Polkit repairs require a root-owned install at /usr/local/bin/oneclick-hotspot (mode 0755 root:root).";

            let exe = Path::new(PRIVILEGED_BIN_PATH);
            let raw_meta = fs::symlink_metadata(exe)
                .map_err(|_| io::Error::new(io::ErrorKind::PermissionDenied, UNSAFE_BIN_MSG))?;
            if raw_meta.file_type().is_symlink() || !raw_meta.is_file() {
                return Err(io::Error::new(
                    io::ErrorKind::PermissionDenied,
                    UNSAFE_BIN_MSG,
                ));
            }
            let canonical = fs::canonicalize(exe)
                .map_err(|_| io::Error::new(io::ErrorKind::PermissionDenied, UNSAFE_BIN_MSG))?;
            if canonical != exe {
                return Err(io::Error::new(
                    io::ErrorKind::PermissionDenied,
                    UNSAFE_BIN_MSG,
                ));
            }
            let meta = fs::symlink_metadata(&canonical)
                .map_err(|_| io::Error::new(io::ErrorKind::PermissionDenied, UNSAFE_BIN_MSG))?;
            let parent_safe = canonical
                .parent()
                .and_then(|p| fs::symlink_metadata(p).ok())
                .is_some_and(|pm| {
                    pm.is_dir()
                        && !pm.file_type().is_symlink()
                        && is_safe_privileged_binary(pm.uid(), pm.mode())
                });
            if meta.file_type().is_symlink()
                || !meta.is_file()
                || !is_safe_privileged_binary(meta.uid(), meta.mode())
                || !parent_safe
            {
                return Err(io::Error::new(
                    io::ErrorKind::PermissionDenied,
                    UNSAFE_BIN_MSG,
                ));
            }
            let spec = build_pkexec_admin_command(PRIVILEGED_BIN_PATH, verbs)?;
            let status = Command::new(&spec.program)
                .args(&spec.args)
                .env("LC_ALL", "C")
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .status()?;
            Ok(status.code().unwrap_or(-1))
        }

        fn is_root(&self) -> bool {
            is_effective_root()
        }
    }

    fn apply_privileged_verb(verb: &str) -> io::Result<()> {
        match verb {
            "enable-nm" => {
                let _ = Command::new("systemctl")
                    .args(["unmask", "NetworkManager"])
                    .status();
                let st = Command::new("systemctl")
                    .args(["enable", "--now", "NetworkManager"])
                    .status()?;
                if st.success() {
                    Ok(())
                } else {
                    Err(io::Error::other(
                        "systemctl enable --now NetworkManager failed",
                    ))
                }
            }
            "unblock-wifi" => {
                let st = Command::new("rfkill").args(["unblock", "wifi"]).status()?;
                if st.success() {
                    Ok(())
                } else {
                    Err(io::Error::other("rfkill unblock wifi failed"))
                }
            }
            "disable-wifi-powersave" => {
                let real = RealLinux::default();
                let iface = real.wifi_interface()?;
                let st = Command::new("iw")
                    .args(["dev", &iface, "set", "power_save", "off"])
                    .status()?;
                if st.success() {
                    Ok(())
                } else {
                    Err(io::Error::other("iw set power_save off failed"))
                }
            }
            "allow-hotspot-firewall" => {
                let real = RealLinux::default();
                let iface = real.wifi_interface()?;
                let fw = detect_firewall();
                match fw.backend {
                    FirewallBackend::Ufw if fw.active => {
                        for args in [
                            vec![
                                "allow", "in", "on", &iface, "to", "any", "port", "67", "proto",
                                "udp",
                            ],
                            vec!["allow", "in", "on", &iface, "to", "any", "port", "53"],
                            vec!["route", "allow", "in", "on", &iface],
                        ] {
                            let st = Command::new("ufw").args(&args).status()?;
                            if !st.success() {
                                return Err(io::Error::other("ufw rule update failed"));
                            }
                        }
                        Ok(())
                    }
                    FirewallBackend::Firewalld if fw.active => {
                        for args in [
                            vec!["--zone=trusted", &format!("--add-interface={iface}")],
                            vec!["--add-service=dhcp"],
                            vec!["--add-service=dns"],
                            vec!["--add-masquerade"],
                        ] {
                            let st = Command::new("firewall-cmd").args(&args).status()?;
                            if !st.success() {
                                return Err(io::Error::other("firewall-cmd update failed"));
                            }
                        }
                        Ok(())
                    }
                    _ => Ok(()),
                }
            }
            _ => Err(io::Error::new(
                io::ErrorKind::InvalidInput,
                "Unknown repair verb",
            )),
        }
    }

    pub fn run_privileged_admin(verbs: &[String]) -> i32 {
        execute_admin_batch(verbs, is_effective_root(), apply_privileged_verb)
    }
}

#[cfg(target_os = "linux")]
pub use linux_os::{RealLinux, current_euid, is_effective_root, run_privileged_admin};

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn nmcli_terse_handles_escaped_colons_and_backslashes() {
        let fields = split_nmcli_terse(r"wlp2s0:wifi:connected:Home\:5G\\Net");
        assert_eq!(fields, vec!["wlp2s0", "wifi", "connected", r"Home:5G\Net"]);
    }

    #[test]
    fn nmcli_devices_active_metered_and_sources_parse_cleanly() {
        let devices = "\
eth0:ethernet:connected:Wired\\:Office
wlp2s0:wifi:connected:OneClickHotspot
wwan0:gsm:connected:LTE-Data
lo:loopback:connected (externally):lo
";
        let active = "\
Wired\\:Office:uuid-1:802-3-ethernet:eth0:yes
OneClickHotspot:uuid-2:802-11-wireless:wlp2s0:no
LTE-Data:uuid-3:gsm:wwan0:no
lo:uuid-4:loopback:lo:no
";
        let mut metered = HashMap::new();
        metered.insert(
            "eth0".to_owned(),
            parse_nmcli_metered("GENERAL.METERED:no (guessed)"),
        );
        metered.insert(
            "wwan0".to_owned(),
            parse_nmcli_metered("GENERAL.METERED:yes (guessed)"),
        );

        let sources = parse_nmcli_sources(devices, active, &metered, HOTSPOT_PROFILE);
        assert_eq!(sources.len(), 2);
        assert_eq!(sources[0].id, "Wired:Office");
        assert!(sources[0].physical);
        assert!(sources[0].default);
        assert!(!sources[0].metered);
        assert!(sources[0].online);

        assert_eq!(sources[1].id, "LTE-Data");
        assert!(sources[1].physical);
        assert!(!sources[1].default);
        assert!(sources[1].metered);
        assert!(sources[1].online);
    }

    #[test]
    fn nmcli_hotspot_profile_parses_escaped_ssid_and_sae() {
        let out = "\
802-11-wireless.ssid:Cafe\\:Hotspot
802-11-wireless.band:a
802-11-wireless-security.key-mgmt:sae
802-11-wireless-security.psk:abcd-efgh-2345-6789
";
        let net = parse_nmcli_hotspot_profile(out).expect("profile");
        assert_eq!(net.ssid, "Cafe:Hotspot");
        assert_eq!(net.band, "5ghz");
        assert!(net.sae);
        assert_eq!(net.pass.text().unwrap(), "abcd-efgh-2345-6789");
    }

    #[test]
    fn iw_phy_detects_ap_concurrent_sta_ap_bands_and_sae() {
        let dual_ok = "\
Wiphy phy0
\tSupported interface modes:
\t\t * IBSS
\t\t * managed
\t\t * AP
\t\t * P2P-client
\tBand 1:
\t\tFrequencies:
\t\t\t* 2412 MHz [1] (20.0 dBm)
\tBand 2:
\t\tFrequencies:
\t\t\t* 5180 MHz [36] (20.0 dBm)
\t\t\t* 5260 MHz [52] (20.0 dBm) (no IR)
\tBand 4:
\t\tFrequencies:
\t\t\t* 5955 MHz [1] (20.0 dBm)
\tSupported extended features:
\t\t * [ SAE_OFFLOAD ]: SAE offload support
\tvalid interface combinations:
\t\t * #{ managed } <= 1, #{ AP, P2P-GO } <= 1,
\t\t   total <= 2, #channels <= 1
";
        let caps = parse_iw_phy(dual_ok);
        assert!(caps.supports_ap);
        assert!(caps.concurrent_sta_ap);
        assert!(caps.supports_5ghz);
        assert!(caps.supports_6ghz);
        assert!(caps.supports_sae);

        let no_concurrent = "\
Wiphy phy0
\tSupported interface modes:
\t\t * managed
\t\t * AP
\tvalid interface combinations:
\t\t * #{ managed, AP } <= 1, total <= 1, #channels <= 1
";
        let caps2 = parse_iw_phy(no_concurrent);
        assert!(caps2.supports_ap);
        assert!(!caps2.concurrent_sta_ap);
        assert!(!caps2.supports_5ghz);
        assert!(!caps2.supports_6ghz);
        assert!(!caps2.supports_sae);
    }

    #[test]
    fn clients_merge_station_neigh_and_sanitized_leases() {
        let stations = parse_iw_station_dump(
            "Station aa:bb:cc:dd:ee:ff (on wlp2s0)\n\tsignal: -42 dBm\nStation 11:22:33:44:55:66 (on wlp2s0)\n",
        );
        assert_eq!(stations, vec!["AA:BB:CC:DD:EE:FF", "11:22:33:44:55:66"]);

        let neigh = parse_ip_neigh(
            "10.42.0.10 lladdr aa:bb:cc:dd:ee:ff REACHABLE\n10.42.0.11 lladdr 11:22:33:44:55:66 STALE\n10.42.0.99 FAILED\n",
        );
        let leases = parse_dnsmasq_leases(
            "1735000000 aa:bb:cc:dd:ee:ff 10.42.0.10 Pixel\u{202E}Phone 01:aa\n1735000000 11:22:33:44:55:66 10.42.0.11 * *\n",
        );
        let clients = merge_clients(&stations, &neigh, &leases);
        assert_eq!(clients.len(), 2);
        assert_eq!(clients[0].mac, "AA:BB:CC:DD:EE:FF");
        assert_eq!(clients[0].address, "10.42.0.10");
        assert_eq!(clients[0].name, "PixelPhone"); // BiDi control stripped
        assert_eq!(clients[1].mac, "11:22:33:44:55:66");
        assert_eq!(clients[1].address, "10.42.0.11");
        assert_eq!(clients[1].name, "");
    }

    #[test]
    fn rfkill_and_power_save_parsers() {
        let rf = parse_rfkill_entries(&[("bluetooth", "1", "0"), ("wlan", "1", "0")]);
        assert!(rf.wifi_present);
        assert!(rf.soft_blocked);
        assert!(!rf.hard_blocked);

        assert_eq!(parse_iw_power_save("Power save: on\n"), Some(true));
        assert_eq!(parse_iw_power_save("Power save: off\n"), Some(false));
        assert_eq!(parse_iw_power_save("unknown"), None);
    }

    #[test]
    fn ip_route_parser_detects_vpn_and_gateway_overlap() {
        let routes = "\
default via 192.168.1.1 dev eth0 proto dhcp metric 100
0.0.0.0/1 dev wg0 scope link
128.0.0.0/1 dev wg0 scope link
10.42.0.0/24 dev wlp2s0 proto kernel scope link src 10.42.0.1
10.42.0.0/16 dev tun0 proto static
";
        let analysis = parse_ip_routes(routes, DEFAULT_GATEWAY, Some("wlp2s0"));
        assert_eq!(analysis.vpn_interfaces, vec!["wg0", "tun0"]);
        assert!(analysis.vpn_default_or_split);
        assert_eq!(analysis.gateway_overlap_cidrs, vec!["10.42.0.0/16"]);
    }

    #[test]
    fn firewall_parsers_detect_ufw_firewalld_and_nft() {
        let ufw_blocked = "\
Status: active
Default: deny (incoming), allow (outgoing), deny (routed)
To Action From
-- ------ ----
22/tcp ALLOW IN Anywhere
";
        let st = parse_ufw_status(ufw_blocked);
        assert!(st.active);
        assert_eq!(st.allows_dhcp, Some(false));
        assert_eq!(st.allows_dns, Some(false));
        assert_eq!(st.allows_forward, Some(false));

        let ufw_allowed = "\
Status: active
Default: deny (incoming), allow (outgoing), deny (routed)
67/udp on wlp2s0 ALLOW IN Anywhere
53 on wlp2s0 ALLOW IN Anywhere
Anywhere on eth0 ALLOW FWD Anywhere on wlp2s0
";
        let st_ok = parse_ufw_status(ufw_allowed);
        assert_eq!(st_ok.allows_dhcp, Some(true));
        assert_eq!(st_ok.allows_dns, Some(true));
        assert_eq!(st_ok.allows_forward, Some(true));

        let fwd = parse_firewalld_status(
            "running\n",
            "public (active)\n  services: ssh dhcpv6-client\n  masquerade: no\n",
        );
        assert!(fwd.active);
        assert_eq!(fwd.allows_dhcp, Some(false));
        assert_eq!(fwd.allows_dns, Some(false));
        assert_eq!(fwd.allows_forward, Some(false));

        let nft = parse_nft_ruleset(
            "table inet filter {\n  chain input { type filter hook input priority 0; policy drop; }\n}\n",
        );
        assert!(nft.active);
        assert_eq!(nft.allows_dhcp, Some(false));
        assert_eq!(nft.allows_dns, Some(false));
        assert_eq!(nft.allows_forward, Some(true));

        // Rules in non-input chains must not satisfy input DHCP/DNS checks, and `counter packets 53` must not match DNS.
        let nft_non_input = parse_nft_ruleset(
            "table inet filter {\n  chain input { type filter hook input priority 0; policy drop;\n    counter packets 53 bytes 100 accept\n  }\n  chain output { type filter hook output priority 0; policy accept;\n    udp dport { 53, 67 } accept\n  }\n}\n",
        );
        assert!(nft_non_input.active);
        assert_eq!(nft_non_input.allows_dhcp, Some(false));
        assert_eq!(nft_non_input.allows_dns, Some(false));

        // Forward drop with explicit accept allows forwarding; unconditional drop blocks even with masquerade.
        let nft_fwd_accept = parse_nft_ruleset(
            "table inet filter {\n  chain forward { type filter hook forward priority 0; policy drop;\n    iifname \"wlan0\" accept\n  }\n}\n",
        );
        assert!(nft_fwd_accept.active);
        assert_eq!(nft_fwd_accept.allows_forward, Some(true));

        let nft_fwd_hard_drop = parse_nft_ruleset(
            "table inet filter {\n  chain forward { type filter hook forward priority 0; policy drop;\n    drop\n  }\n}\ntable ip nat {\n  chain postrouting { type nat hook postrouting priority 100; policy accept;\n    masquerade\n  }\n}\n",
        );
        assert!(nft_fwd_hard_drop.active);
        assert_eq!(nft_fwd_hard_drop.allows_forward, Some(false));
    }

    #[test]
    fn safe_privileged_binary_requires_root_and_non_writable_bits() {
        assert!(is_safe_privileged_binary(0, 0o100755));
        assert!(is_safe_privileged_binary(0, 0o0755));
        assert!(is_safe_privileged_binary(0, 0o0500));
        assert!(!is_safe_privileged_binary(1000, 0o100755));
        assert!(!is_safe_privileged_binary(0, 0o100775));
        assert!(!is_safe_privileged_binary(0, 0o100757));
        assert!(!is_safe_privileged_binary(0, 0o100777));
    }

    #[test]
    fn nmcli_configure_never_puts_passphrase_in_argv_and_disables_history() {
        let secret = "v3ry-S3cret-Passphrase-42!";
        let net = Network {
            ssid: "SecureAP".to_owned(),
            pass: Sensitive::from(secret.to_owned()),
            sae: true,
            band: "5ghz".to_owned(),
        };
        let cmds = build_nmcli_configure_commands(HOTSPOT_PROFILE, "wlp2s0", &net, false).unwrap();
        assert_eq!(cmds.len(), 3);
        for cmd in &cmds {
            for arg in &cmd.args {
                assert!(
                    !arg.contains(secret),
                    "SECURITY VIOLATION: passphrase appeared in argv: {arg}"
                );
            }
            assert!(
                cmd.env_overrides
                    .iter()
                    .any(|(k, v)| k == "NMCLI_HISTORY_FILE" && v == "/dev/null"),
                "NMCLI_HISTORY_FILE=/dev/null must be set"
            );
        }
        let edit_cmd = &cmds[2];
        let stdin_bytes = edit_cmd
            .stdin_secret
            .as_ref()
            .expect("stdin secret")
            .text()
            .unwrap();
        assert!(stdin_bytes.contains(secret));
        assert!(stdin_bytes.contains("save persistent"));
    }

    #[test]
    fn admin_batch_rejects_non_root_and_invalid_verbs() {
        let mut ran = Vec::new();
        // Non-root must fail with -1 without running anything
        assert_eq!(
            execute_admin_batch(&["enable-nm"], false, |v| {
                ran.push(v.to_owned());
                Ok(())
            }),
            -1
        );
        assert!(ran.is_empty());

        // Unknown / duplicate / empty must fail with -1 without running anything
        assert_eq!(
            execute_admin_batch(&["enable-nm", "evil"], true, |v| {
                ran.push(v.to_owned());
                Ok(())
            }),
            -1
        );
        assert!(ran.is_empty());

        // Valid batch returns bitmask of failures
        let mask = execute_admin_batch(
            &["enable-nm", "unblock-wifi", "disable-wifi-powersave"],
            true,
            |v| {
                ran.push(v.to_owned());
                if v == "unblock-wifi" {
                    Err(io::Error::other("rfkill failed"))
                } else {
                    Ok(())
                }
            },
        );
        assert_eq!(mask, 1 << 1);
        assert_eq!(
            ran,
            vec!["enable-nm", "unblock-wifi", "disable-wifi-powersave"]
        );
    }
}
