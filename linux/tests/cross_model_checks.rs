//! Independent cross-model checks of the Linux port (39ed497), through the public API only.
use oneclick_hotspot::cli::{self, Action, Exit, MAX_ADMIN_VERBS, VERBS};
use oneclick_hotspot::diagnose::{Check, Verdict};
use oneclick_hotspot::platform::{Network, Sensitive, State};
use oneclick_hotspot::storage::{self, XdgPaths};
use oneclick_hotspot::system::{
    self, FirewallBackend, HOTSPOT_PROFILE, build_nmcli_configure_commands,
    build_pkexec_admin_command, execute_admin_batch, merge_clients, parse_dnsmasq_leases,
    parse_firewalld_status, parse_ip_neigh, parse_ip_routes, parse_iw_phy, parse_nft_ruleset,
    parse_rfkill_entries, parse_ufw_status, split_nmcli_terse,
};
use std::collections::HashMap;
use std::io;
use std::path::PathBuf;

const BS: char = '\\';

fn ch(code: u32) -> char {
    char::from_u32(code).unwrap()
}

fn net(ssid: &str, pass: &str, sae: bool, band: &str) -> Network {
    Network {
        ssid: ssid.to_owned(),
        pass: Sensitive::from(pass.to_owned()),
        sae,
        band: band.to_owned(),
    }
}

fn args(list: &[&str]) -> Vec<String> {
    list.iter().map(|s| (*s).to_owned()).collect()
}

// --- Passphrase never in argv -------------------------------------------------

const HOSTILE_PASSWORDS: [&str; 9] = [
    "-rf --all-files",
    "--ssid=evil value",
    "pass:word:with:colons",
    "quote'single\"double`back",
    "  leading and trailing  ",
    "$(reboot);|&>/dev/null",
    "percent%s%n%x and #hash",
    "~!@#$%^&*()_+{}|:<>?-=[];',./",
    "12345678",
];

#[test]
fn passphrase_never_reaches_argv_for_hostile_values() {
    for pass in HOSTILE_PASSWORDS {
        for exists in [false, true] {
            let cmds = build_nmcli_configure_commands(
                HOTSPOT_PROFILE,
                "wlp2s0",
                &net("CafeNet", pass, false, "auto"),
                exists,
            )
            .unwrap_or_else(|e| panic!("{pass:?}: {e}"));
            assert_eq!(cmds.len(), if exists { 2 } else { 3 });
            for cmd in &cmds {
                assert_eq!(cmd.program, "nmcli");
                for arg in &cmd.args {
                    assert!(!arg.contains(pass), "passphrase in argv: {arg:?}");
                }
                let debug = format!("{cmd:?}");
                assert!(!debug.contains(pass), "passphrase in Debug output");
                for (key, value) in [
                    ("NMCLI_HISTORY_FILE", "/dev/null"),
                    ("HISTFILE", "/dev/null"),
                    ("LC_ALL", "C"),
                ] {
                    assert!(
                        cmd.env_overrides
                            .iter()
                            .any(|(k, v)| k == key && v == value),
                        "{key} missing on {:?}",
                        cmd.args
                    );
                }
            }
            // Only the last command gets a secret, on stdin, as exactly three editor lines.
            assert!(
                cmds[..cmds.len() - 1]
                    .iter()
                    .all(|c| c.stdin_secret.is_none())
            );
            let last = cmds.last().unwrap();
            assert_eq!(last.args, args(&["connection", "edit", HOTSPOT_PROFILE]));
            let script = last.stdin_secret.as_ref().unwrap().text().unwrap();
            assert_eq!(
                script,
                format!("set 802-11-wireless-security.psk {pass}\nsave persistent\nquit\n")
            );
            assert_eq!(
                script.matches('\n').count(),
                3,
                "no injected editor command"
            );
        }
    }
}

#[test]
fn argv_is_identical_whatever_the_passphrase() {
    // The strongest form of the invariant: argv can't depend on the secret at all.
    for (a, b) in [
        ("first-secret-1", "second-secret-2"),
        ("aaaaaaaa", "--------"),
    ] {
        for sae in [false, true] {
            let left = build_nmcli_configure_commands(
                HOTSPOT_PROFILE,
                "wlan0",
                &net("Same", a, sae, "5ghz"),
                false,
            )
            .unwrap();
            let right = build_nmcli_configure_commands(
                HOTSPOT_PROFILE,
                "wlan0",
                &net("Same", b, sae, "5ghz"),
                false,
            )
            .unwrap();
            let l: Vec<_> = left.iter().map(|c| (&c.program, &c.args)).collect();
            let r: Vec<_> = right.iter().map(|c| (&c.program, &c.args)).collect();
            assert_eq!(l, r);
        }
    }
}

#[test]
fn passphrases_that_could_inject_editor_lines_are_refused_before_any_command() {
    for pass in [
        "line one\nset connection.id pwned",
        "carriage\rreturn1",
        "tab\tinside1",
        "nul\0inside1",
        "short",
        &"x".repeat(64),
        "caf\u{e9}-password",
    ] {
        let result = build_nmcli_configure_commands(
            HOTSPOT_PROFILE,
            "wlan0",
            &net("Net", pass, false, "auto"),
            false,
        );
        assert_eq!(
            result.map(|c| c.len()).unwrap_err().kind(),
            io::ErrorKind::InvalidInput,
            "{pass:?}"
        );
    }
}

#[test]
fn profile_and_interface_tokens_are_validated() {
    let good = net("Net", "password1", false, "auto");
    for (profile, iface) in [
        ("", "wlan0"),
        ("Hot/spot", "wlan0"),
        (HOTSPOT_PROFILE, ""),
        (HOTSPOT_PROFILE, "wl\nan0"),
        (HOTSPOT_PROFILE, "../../etc"),
        (&"p".repeat(65) as &str, "wlan0"),
    ] {
        assert!(build_nmcli_configure_commands(profile, iface, &good, true).is_err());
    }
    // Band names map to nmcli's a/bg, and anything else clears the band.
    for (band, expected) in [
        ("5ghz", "a"),
        ("a", "a"),
        ("2.4ghz", "bg"),
        ("bg", "bg"),
        ("6ghz", ""),
        ("auto", ""),
        ("", ""),
    ] {
        let cmds = build_nmcli_configure_commands(
            HOTSPOT_PROFILE,
            "wlan0",
            &net("Net", "password1", false, band),
            true,
        )
        .unwrap();
        let modify = &cmds[0].args;
        let at = modify
            .iter()
            .position(|a| a == "802-11-wireless.band")
            .unwrap();
        assert_eq!(modify[at + 1], expected, "{band}");
    }
}

// --- Parsers ------------------------------------------------------------------

#[test]
fn nmcli_terse_unescapes_colons_and_backslashes_only() {
    let line = format!("a{BS}:b:c{BS}{BS}d::tail{BS}");
    assert_eq!(split_nmcli_terse(&line), vec!["a:b", "c\\d", "", "tail\\"]);
    assert_eq!(split_nmcli_terse(""), vec![""]);
    assert_eq!(split_nmcli_terse(":"), vec!["", ""]);
    // A backslash before any other character just yields that character.
    assert_eq!(split_nmcli_terse(&format!("{BS}n{BS}x")), vec!["nx"]);
}

const PHY_AP_STA: &str = "\
Wiphy phy0
\tSupported interface modes:
\t\t * IBSS
\t\t * managed
\t\t * AP
\t\t * AP/VLAN
\t\t * monitor
\tBand 1:
\t\tFrequencies:
\t\t\t* 2412.0 MHz [1] (20.0 dBm)
\tBand 2:
\t\tFrequencies:
\t\t\t* 5180.0 MHz [36] (23.0 dBm)
\tSupported extended features:
\t\t* [ SAE_OFFLOAD ]: SAE offload
\tvalid interface combinations:
\t\t * #{ managed } <= 1, #{ AP, P2P-client, P2P-GO } <= 1, #{ P2P-device } <= 1,
\t\t   total <= 3, #channels <= 2
";

#[test]
fn iw_phy_reads_wrapped_combinations_and_capabilities() {
    let caps = parse_iw_phy(PHY_AP_STA);
    assert!(caps.supports_ap);
    assert!(caps.concurrent_sta_ap);
    assert!(caps.supports_5ghz);
    assert!(!caps.supports_6ghz);
    assert!(caps.supports_sae);
}

#[test]
fn iw_phy_single_radio_or_missing_ap_is_not_concurrent() {
    // Only AP/VLAN, never AP itself.
    let no_ap = PHY_AP_STA.replace("\t\t * AP\n", "");
    assert!(!parse_iw_phy(&no_ap).supports_ap);
    // One interface at a time.
    let single = PHY_AP_STA
        .replace(
            "#{ managed } <= 1, #{ AP, P2P-client, P2P-GO } <= 1, #{ P2P-device } <= 1,",
            "#{ managed, AP } <= 1,",
        )
        .replace("total <= 3", "total <= 1");
    assert!(!parse_iw_phy(&single).concurrent_sta_ap);
    // STA and AP each allowed, but only in different combinations.
    let split = "\
Wiphy phy1
\tSupported interface modes:
\t\t * managed
\t\t * AP
\tvalid interface combinations:
\t\t * #{ managed } <= 2, total <= 2, #channels <= 1
\t\t * #{ AP } <= 1, total <= 1, #channels <= 1
";
    let caps = parse_iw_phy(split);
    assert!(caps.supports_ap);
    assert!(!caps.concurrent_sta_ap);
    // Shared group allowing two, wrapped onto a continuation line.
    let shared = "\
\tvalid interface combinations:
\t\t * #{ managed, AP } <= 2,
\t\t   total <= 2, #channels <= 1
";
    assert!(parse_iw_phy(shared).concurrent_sta_ap);
    // A total below two vetoes an otherwise good combination.
    let capped = "\
\tvalid interface combinations:
\t\t * #{ managed } <= 1, #{ AP } <= 1,
\t\t   total <= 1, #channels <= 1
";
    assert!(!parse_iw_phy(capped).concurrent_sta_ap);
    assert_eq!(parse_iw_phy(""), system::WifiCapabilities::default());
}

#[test]
fn iw_phy_ignores_disabled_and_no_ir_channels() {
    let text = PHY_AP_STA.replace(
        "* 5180.0 MHz [36] (23.0 dBm)",
        "* 5180.0 MHz [36] (disabled)\n\t\t\t* 5200.0 MHz [40] (20.0 dBm) (no IR)\n\t\t\t* 5955.0 MHz [1] (disabled)",
    );
    let caps = parse_iw_phy(&text);
    assert!(!caps.supports_5ghz);
    assert!(!caps.supports_6ghz);
}

#[test]
fn iw_phy_ignores_no_ir_radar_channels() {
    let text = PHY_AP_STA.replace(
        "* 5180.0 MHz [36] (23.0 dBm)",
        "* 5260.0 MHz [52] (20.0 dBm) (no IR, radar detection)",
    );
    assert!(!parse_iw_phy(&text).supports_5ghz);
}

#[test]
fn routes_detect_split_default_vpn_and_gateway_conflicts() {
    let routes = "\
0.0.0.0/1 via 10.8.0.1 dev tun0
128.0.0.0/1 via 10.8.0.1 dev tun0
default via 192.168.1.1 dev wlp2s0 proto dhcp metric 600
10.42.0.0/24 dev wlp2s0 proto kernel scope link src 10.42.0.1 metric 600
10.0.0.0/8 dev wg0 scope link
192.168.1.0/24 dev wlp2s0 proto kernel scope link src 192.168.1.20 metric 600
";
    let with_ap = parse_ip_routes(routes, "10.42.0.1", Some("wlp2s0"));
    assert_eq!(with_ap.vpn_interfaces, vec!["tun0", "wg0"]);
    assert!(with_ap.vpn_default_or_split);
    // The hotspot's own subnet is expected; the VPN's 10/8 is a real conflict.
    assert_eq!(with_ap.gateway_overlap_cidrs, vec!["10.0.0.0/8"]);
    let hotspot_off = parse_ip_routes(routes, "10.42.0.1", None);
    assert_eq!(
        hotspot_off.gateway_overlap_cidrs,
        vec!["10.42.0.0/24", "10.0.0.0/8"]
    );
    // A VPN carrying only specific routes, at any metric, isn't a default route.
    let narrow = "\
default via 192.168.1.1 dev eth0 metric 100
172.16.0.0/12 dev wg0 metric 50
";
    let r = parse_ip_routes(narrow, "10.42.0.1", None);
    assert_eq!(r.vpn_interfaces, vec!["wg0"]);
    assert!(!r.vpn_default_or_split);
    assert!(r.gateway_overlap_cidrs.is_empty());
    let full = parse_ip_routes("default dev tailscale0 metric 5\n", "10.42.0.1", None);
    assert!(full.vpn_default_or_split);
    // Garbage, duplicate and blank lines change nothing.
    let noisy = "\n\n10.42.0.0/16 dev docker0\n10.42.0.0/16 dev docker0\nnot a route\n";
    assert_eq!(
        parse_ip_routes(noisy, "10.42.0.1", None).gateway_overlap_cidrs,
        vec!["10.42.0.0/16"]
    );
}

#[test]
fn rfkill_combines_radios_and_tells_soft_from_hard() {
    let none = parse_rfkill_entries(&[("bluetooth", "1", "1")]);
    assert!(!none.wifi_present && !none.soft_blocked && !none.hard_blocked);
    let mixed = parse_rfkill_entries(&[
        ("wlan", "0\n", "0\n"),
        ("bluetooth", "1", "1"),
        ("WLAN", " 1 ", "0"),
    ]);
    assert!(mixed.wifi_present && mixed.soft_blocked && !mixed.hard_blocked);
    let hard = parse_rfkill_entries(&[("wlan", "0", "1")]);
    assert!(hard.hard_blocked && !hard.soft_blocked);
    assert_eq!(parse_rfkill_entries(&[]), system::RfkillStatus::default());
}

#[test]
fn firewall_parsers_handle_inactive_trusted_and_partial_rules() {
    let inactive = parse_ufw_status("Status: inactive\n");
    assert_eq!(inactive.backend, FirewallBackend::Ufw);
    assert!(!inactive.active);
    assert!(!parse_ufw_status("").active);
    let open = parse_ufw_status(
        "Status: active\nDefault: allow (incoming), allow (outgoing), allow (routed)\n",
    );
    assert_eq!(
        (open.allows_dhcp, open.allows_dns, open.allows_forward),
        (Some(true), Some(true), Some(true))
    );
    let trusted = parse_firewalld_status("running", "trusted (active)\n  target: ACCEPT\n");
    assert_eq!(
        (
            trusted.allows_dhcp,
            trusted.allows_dns,
            trusted.allows_forward
        ),
        (Some(true), Some(true), Some(true))
    );
    let partial = parse_firewalld_status(
        "running\n",
        "public (active)\n  services: dhcpv6-client dns\n  masquerade: yes\n",
    );
    // dhcpv6-client is not DHCPv4.
    assert_eq!(
        (
            partial.allows_dhcp,
            partial.allows_dns,
            partial.allows_forward
        ),
        (Some(false), Some(true), Some(true))
    );
    assert!(!parse_firewalld_status("not running", "").active);
    assert!(!parse_nft_ruleset("  \n").active);
    let accept_all = parse_nft_ruleset(
        "table inet filter {\n chain input { type filter hook input priority 0; policy accept; }\n}\n",
    );
    assert!(!accept_all.active);
    let input_open_for_hotspot = parse_nft_ruleset(
        "table inet filter {\n chain input { type filter hook input priority 0; policy drop;\n  udp dport 67 accept\n  udp dport 53 accept\n }\n}\n",
    );
    assert!(input_open_for_hotspot.active);
    assert_eq!(input_open_for_hotspot.allows_dhcp, Some(true));
    assert_eq!(input_open_for_hotspot.allows_dns, Some(true));
}

#[test]
fn nft_forward_drop_with_open_input_is_reported_exactly() {
    // The shape Docker's iptables-nft leaves behind.
    let docker = "\
table ip filter {
\tchain INPUT {
\t\ttype filter hook input priority filter; policy accept;
\t}
\tchain FORWARD {
\t\ttype filter hook forward priority filter; policy drop;
\t\tcounter packets 0 bytes 0 jump DOCKER-USER
\t}
}
table ip nat {
\tchain POSTROUTING {
\t\ttype nat hook postrouting priority srcnat; policy accept;
\t\tmasquerade
\t}
}
";
    let st = parse_nft_ruleset(docker);
    assert!(st.active);
    assert_eq!(st.allows_dhcp, Some(true));
    assert_eq!(st.allows_dns, Some(true));
    assert_eq!(st.allows_forward, Some(false));
}

#[test]
fn ufw_mdns_rule_is_not_mistaken_for_dns() {
    let st = parse_ufw_status(
        "Status: active\nDefault: deny (incoming), allow (outgoing), deny (routed)\n\
         5353/udp                   ALLOW IN    Anywhere\n",
    );
    assert_eq!(st.allows_dns, Some(false));
}

#[test]
fn leases_and_neighbours_merge_with_sanitized_names() {
    let zwsp = ch(0x200b);
    let rlo = ch(0x202e);
    let leases_text = format!(
        "1733000000 AA-BB-CC-DD-EE-01 10.42.0.23 Ph{zwsp}one{rlo} 01:aa\n\
         1733000000 aabbccddee02 10.42.0.24 * *\n\
         1733000000 not-a-mac 10.42.0.25 bad *\n\
         1733000000 aa:bb:cc:dd:ee:03 999.1.1.1 bad *\n\
         short line\n\
         \n"
    );
    let leases = parse_dnsmasq_leases(&leases_text);
    assert_eq!(leases.len(), 2);
    assert_eq!(
        leases["AA:BB:CC:DD:EE:01"],
        ("10.42.0.23".to_owned(), "Phone".to_owned())
    );
    assert_eq!(leases["AA:BB:CC:DD:EE:02"].1, "");
    let neigh = parse_ip_neigh(
        "10.42.0.50 lladdr aa:bb:cc:dd:ee:04 REACHABLE\n\
         10.42.0.51 lladdr aa:bb:cc:dd:ee:05 FAILED\n\
         fe80::1 lladdr aa:bb:cc:dd:ee:06 STALE\n\
         10.42.0.23 lladdr aa:bb:cc:dd:ee:01 STALE\n",
    );
    assert!(!neigh.contains_key("AA:BB:CC:DD:EE:05"));
    assert!(!neigh.contains_key("AA:BB:CC:DD:EE:06"));
    let stations: Vec<String> = [
        "AA:BB:CC:DD:EE:01",
        "AA:BB:CC:DD:EE:04",
        "AA:BB:CC:DD:EE:07",
    ]
    .iter()
    .map(|s| (*s).to_owned())
    .collect();
    let clients = merge_clients(&stations, &neigh, &leases);
    assert_eq!(clients.len(), 3);
    assert_eq!(
        (clients[0].address.as_str(), clients[0].name.as_str()),
        ("10.42.0.23", "Phone")
    );
    assert_eq!(
        (clients[1].address.as_str(), clients[1].name.as_str()),
        ("10.42.0.50", "")
    );
    assert_eq!(
        (clients[2].address.as_str(), clients[2].name.as_str()),
        ("", "")
    );
    assert!(merge_clients(&[], &neigh, &leases).is_empty());
    let empty: HashMap<String, (String, String)> = HashMap::new();
    assert!(parse_dnsmasq_leases("").is_empty() && empty.is_empty());
}

// --- CLI and admin ------------------------------------------------------------

#[test]
fn admin_batches_reject_empty_unknown_case_variant_duplicate_and_oversized() {
    let none: [&str; 0] = [];
    assert!(!cli::valid_batch(&none));
    assert!(!cli::valid_batch(&["reboot"]));
    assert!(!cli::valid_batch(&["ENABLE-NM"]));
    assert!(!cli::valid_batch(&["enable-nm "]));
    assert!(!cli::valid_batch(&["enable-nm", "enable-nm"]));
    assert!(!cli::valid_batch(&["enable-nm", "--on"]));
    assert!(cli::valid_batch(&VERBS));
    let mut reversed = VERBS;
    reversed.reverse();
    assert!(cli::valid_batch(&reversed));
    let oversized: Vec<String> = (0..=MAX_ADMIN_VERBS)
        .map(|i| VERBS[i % 4].to_owned())
        .collect();
    assert!(!cli::valid_batch(&oversized));
    // Every rejection happens before anything runs, root or not.
    let mut ran = 0;
    for verbs in [
        vec![],
        vec!["ENABLE-NM"],
        vec!["unblock-wifi", "unblock-wifi"],
    ] {
        assert_eq!(
            execute_admin_batch(&verbs, true, |_| {
                ran += 1;
                Ok(())
            }),
            -1
        );
    }
    assert_eq!(
        execute_admin_batch(&["unblock-wifi"], false, |_| {
            ran += 1;
            Ok(())
        }),
        -1
    );
    assert_eq!(ran, 0);
    // Failures are a bitmask by position.
    let mask = execute_admin_batch(&VERBS, true, |v| {
        if v == "unblock-wifi" || v == "allow-hotspot-firewall" {
            Err(io::Error::other("x"))
        } else {
            Ok(())
        }
    });
    assert_eq!(mask, 0b1010);
}

#[test]
fn pkexec_command_is_argv_only_and_refuses_bad_input() {
    let spec = build_pkexec_admin_command(
        "/usr/local/bin/oneclick-hotspot",
        &["unblock-wifi", "enable-nm"],
    )
    .unwrap();
    assert_eq!(spec.program, "pkexec");
    assert_eq!(
        spec.args,
        args(&[
            "/usr/local/bin/oneclick-hotspot",
            "--admin",
            "unblock-wifi",
            "enable-nm"
        ])
    );
    assert!(spec.stdin_secret.is_none());
    assert!(build_pkexec_admin_command("", &["enable-nm"]).is_err());
    assert!(build_pkexec_admin_command("/bin/x\0y", &["enable-nm"]).is_err());
    assert!(build_pkexec_admin_command("/bin/x", &["enable-nm; reboot"]).is_err());
    assert!(build_pkexec_admin_command("/bin/x", &[]).is_err());
}

#[test]
fn cli_parse_and_exit_codes_cover_every_outcome() {
    assert_eq!(cli::parse(&[]), Action::Gui);
    for (arg, action) in [
        ("--on", Action::On),
        ("--OFF", Action::Off),
        ("--Toggle", Action::Toggle),
        ("--status", Action::Status),
        ("--tray", Action::Tray),
        ("--diagnose", Action::Diagnose),
        ("--qr", Action::Qr),
        ("--json", Action::Json),
        ("--version", Action::Version),
        ("--help", Action::Help),
    ] {
        assert_eq!(cli::parse(&args(&[arg])), action, "{arg}");
    }
    for bad in [
        args(&["--on", "--off"]),
        args(&["--on", "extra"]),
        args(&["--unknown"]),
        args(&["on"]),
        args(&["-on"]),
        args(&[""]),
        args(&["--status", ""]),
        args(&["--Admin", "enable-nm"]),
        args(&["--admin="]),
        vec!["--on".to_owned(); cli::MAX_ARGS + 1],
    ] {
        assert_eq!(cli::parse(&bad), Action::Invalid, "{bad:?}");
    }
    // --admin hands its verbs over unvalidated by parse; the batch check guards them.
    let admin = args(&["--admin", "enable-nm", "ENABLE-NM"]);
    match cli::parse(&admin) {
        Action::Admin(verbs) => assert!(!cli::valid_batch(verbs)),
        other => panic!("{other:?}"),
    }
    assert_eq!(cli::parse(&args(&["--admin"])), Action::Admin(&[]));
    let codes: Vec<i32> = [
        Exit::Ok,
        Exit::Error,
        Exit::InvalidArgs,
        Exit::Off,
        Exit::MeteredConsentRequired,
        Exit::BusyOrElevated,
        Exit::Failed,
    ]
    .iter()
    .map(|e| e.code())
    .collect();
    assert_eq!(codes, (0..=6).collect::<Vec<_>>());
    assert_eq!(cli::status_exit(State::On), Exit::Ok);
    assert_eq!(cli::status_exit(State::Off), Exit::Off);
    for state in [
        State::Starting,
        State::Stopping,
        State::Error,
        State::Unknown,
    ] {
        assert_eq!(cli::status_exit(state), Exit::Error, "{state:?}");
    }
    assert_eq!(
        cli::format_status(State::On, -3, 0),
        "state=on clients=0 max=8"
    );
}

// --- ZIP and support bundle ---------------------------------------------------

fn u16_at(b: &[u8], at: usize) -> u16 {
    u16::from_le_bytes([b[at], b[at + 1]])
}

fn u32_at(b: &[u8], at: usize) -> u32 {
    u32::from_le_bytes([b[at], b[at + 1], b[at + 2], b[at + 3]])
}

// Reads a stored ZIP through its central directory, checking every header field.
fn read_zip(zip: &[u8]) -> Vec<(String, Vec<u8>)> {
    let eocd = zip.len() - 22;
    assert_eq!(u32_at(zip, eocd), 0x0605_4b50);
    let count = u16_at(zip, eocd + 10) as usize;
    assert_eq!(u16_at(zip, eocd + 8) as usize, count);
    let cd_size = u32_at(zip, eocd + 12) as usize;
    let cd_offset = u32_at(zip, eocd + 16) as usize;
    assert_eq!(cd_offset + cd_size, eocd);
    let mut entries = Vec::new();
    let mut at = cd_offset;
    for _ in 0..count {
        assert_eq!(u32_at(zip, at), 0x0201_4b50);
        assert_eq!(u16_at(zip, at + 10), 0, "stored");
        let crc = u32_at(zip, at + 16);
        let size = u32_at(zip, at + 20) as usize;
        assert_eq!(u32_at(zip, at + 24) as usize, size);
        let name_len = u16_at(zip, at + 28) as usize;
        let local = u32_at(zip, at + 42) as usize;
        let name = String::from_utf8(zip[at + 46..at + 46 + name_len].to_vec()).unwrap();
        assert_eq!(u32_at(zip, local), 0x0403_4b50);
        assert_eq!(u32_at(zip, local + 14), crc);
        assert_eq!(u16_at(zip, local + 26) as usize, name_len);
        assert_eq!(&zip[local + 30..local + 30 + name_len], name.as_bytes());
        let data_at = local + 30 + name_len + u16_at(zip, local + 28) as usize;
        let data = zip[data_at..data_at + size].to_vec();
        assert_eq!(storage::crc32(&data), crc, "{name}");
        entries.push((name, data));
        at += 46 + name_len;
    }
    assert_eq!(at, eocd);
    entries
}

#[test]
fn stored_zip_has_valid_headers_and_crc32() {
    assert_eq!(storage::crc32(b"123456789"), 0xCBF4_3926);
    assert_eq!(storage::crc32(b""), 0);
    let empty = storage::build_stored_zip(&[]).unwrap();
    assert_eq!(empty.len(), 22);
    assert!(read_zip(&empty).is_empty());
    let entries = vec![
        ("a.txt", b"hello".to_vec()),
        ("empty.txt", Vec::new()),
        ("caf\u{e9}/\u{65e5}.txt", vec![0u8, 255, 10, 13]),
    ];
    let zip = storage::build_stored_zip(&entries).unwrap();
    let read = read_zip(&zip);
    assert_eq!(read.len(), 3);
    for ((name, data), (rn, rd)) in entries.iter().zip(&read) {
        assert_eq!(name, rn);
        assert_eq!(data, rd);
    }
    let long = "n".repeat(u16::MAX as usize + 1);
    assert!(storage::build_stored_zip(&[(&long, vec![])]).is_err());
}

fn temp_root(tag: &str) -> PathBuf {
    let dir = std::env::temp_dir().join(format!(
        "och-cross-{tag}-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    std::fs::create_dir_all(&dir).unwrap();
    dir
}

#[test]
fn support_bundle_redacts_secrets_names_and_addresses() {
    let root = temp_root("bundle");
    let paths = XdgPaths::from_roots(&root.join("config"), &root.join("state"));
    std::fs::create_dir_all(&paths.state_dir).unwrap();
    let ssid = "Cafe-Corner";
    let pass = "s3cret:pa ss";
    std::fs::write(
        paths.log_file(),
        format!(
            "1 joined {ssid} with {pass}\n2 client aa:bb:cc:dd:ee:ff at 10.42.0.23 via fe80::1c2b:3d4e\n"
        ),
    )
    .unwrap();
    std::fs::write(paths.old_log_file(), format!("0 old {ssid} 192.168.1.20\n")).unwrap();
    let checks = vec![Check {
        id: "dns".to_owned(),
        name: "DNS".to_owned(),
        verdict: Verdict::Fail,
        detail: format!("No DNS reply on {ssid} from 10.42.0.1 ({pass})"),
        fix_label: None,
        admin_verbs: vec![],
        manual_steps: Some("Restart 2001:db8::1".to_owned()),
    }];
    let dest = root.join("out").join("bundle.zip");
    storage::write_support_bundle(&dest, &paths, &checks, &[ssid], pass).unwrap();
    let zip = std::fs::read(&dest).unwrap();
    let entries = read_zip(&zip);
    let names: Vec<&str> = entries.iter().map(|(n, _)| n.as_str()).collect();
    assert_eq!(
        names,
        vec![
            "THIRD-PARTY-NOTICES.txt",
            "about.txt",
            "diagnostics.txt",
            storage::OLD_LOG_NAME,
            storage::LOG_NAME
        ]
    );
    let all = String::from_utf8_lossy(&zip);
    for leaked in [
        pass,
        ssid,
        "aa:bb:cc",
        "10.42.0",
        "192.168.1.20",
        "fe80::",
        "2001:db8",
    ] {
        assert!(!all.contains(leaked), "bundle leaked {leaked:?}");
    }
    let log = String::from_utf8(entries[4].1.clone()).unwrap();
    assert!(log.contains("[password]") && log.contains("[network name]"));
    assert!(log.contains("[MAC address]") && log.contains("[IPv4 address]"));
    assert!(log.contains("[IPv6 address]"));
    // No temporary file is left next to the bundle.
    let leftovers: Vec<_> = std::fs::read_dir(dest.parent().unwrap())
        .unwrap()
        .map(|e| e.unwrap().file_name())
        .collect();
    assert_eq!(leftovers.len(), 1);
    // A directory destination is refused without writing anything.
    assert!(storage::write_support_bundle(&root, &paths, &checks, &[ssid], pass).is_err());
    let _ = std::fs::remove_dir_all(&root);
}
