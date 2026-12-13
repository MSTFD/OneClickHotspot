use crate::platform::Source;
use crate::system::{
    DEFAULT_GATEWAY, FirewallBackend, FirewallStatus, RfkillStatus, RouteAnalysis, WifiCapabilities,
};
use hotspot_core::{DnsProbeStatus, pick_best_source};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Verdict {
    Pass,
    Warn,
    Fail,
    Skipped,
    CantCheck,
}

impl Verdict {
    pub fn label(self) -> &'static str {
        match self {
            Self::Pass => "Pass",
            Self::Warn => "Warning",
            Self::Fail => "Problem",
            Self::Skipped => "Skipped",
            Self::CantCheck => "Can't check",
        }
    }

    pub fn is_problem(self) -> bool {
        matches!(self, Self::Warn | Self::Fail)
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Check {
    pub id: String,
    pub name: String,
    pub verdict: Verdict,
    pub detail: String,
    pub fix_label: Option<String>,
    pub admin_verbs: Vec<String>,
    pub manual_steps: Option<String>,
}

#[derive(Clone, Debug)]
pub struct Facts {
    pub nm_installed: bool,
    pub nm_running: bool,
    pub dnsmasq_installed: bool,
    pub wifi_iface: Option<String>,
    pub wifi_caps: WifiCapabilities,
    pub rfkill: RfkillStatus,
    pub power_save_on: Option<bool>,
    pub sources: Vec<Source>,
    pub hotspot_on: bool,
    pub hotspot_ap_iface: Option<String>,
    pub gateway_ip: String,
    pub routes: RouteAnalysis,
    pub firewall: FirewallStatus,
    pub dns_probe: Option<DnsProbeStatus>,
    pub configured_band: String,
    pub configured_sae: bool,
}

impl Default for Facts {
    fn default() -> Self {
        Self {
            nm_installed: true,
            nm_running: true,
            dnsmasq_installed: true,
            wifi_iface: None,
            wifi_caps: WifiCapabilities::default(),
            rfkill: RfkillStatus::default(),
            power_save_on: None,
            sources: Vec::new(),
            hotspot_on: false,
            hotspot_ap_iface: None,
            gateway_ip: DEFAULT_GATEWAY.to_owned(),
            routes: RouteAnalysis::default(),
            firewall: FirewallStatus::default(),
            dns_probe: None,
            configured_band: "auto".to_owned(),
            configured_sae: false,
        }
    }
}

pub fn run_diagnostics(facts: &Facts) -> Vec<Check> {
    let mut checks = Vec::with_capacity(11);

    // 1. NetworkManager service
    checks.push(if !facts.nm_installed {
        Check {
            id: "networkmanager".to_owned(),
            name: "NetworkManager".to_owned(),
            verdict: Verdict::Fail,
            detail: "nmcli was not found. One Click Hotspot uses NetworkManager to manage the Wi-Fi hotspot.".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: Some("Install NetworkManager (for example: sudo apt install network-manager).".to_owned()),
        }
    } else if !facts.nm_running {
        Check {
            id: "networkmanager".to_owned(),
            name: "NetworkManager".to_owned(),
            verdict: Verdict::Fail,
            detail: "NetworkManager is installed, but the service is not running.".to_owned(),
            fix_label: Some("Start NetworkManager".to_owned()),
            admin_verbs: vec!["enable-nm".to_owned()],
            manual_steps: Some("Run: sudo systemctl enable --now NetworkManager".to_owned()),
        }
    } else {
        Check {
            id: "networkmanager".to_owned(),
            name: "NetworkManager".to_owned(),
            verdict: Verdict::Pass,
            detail: "NetworkManager is running.".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        }
    });

    // 2. dnsmasq (DHCP/DNS for ipv4.method=shared)
    checks.push(if facts.dnsmasq_installed {
        Check {
            id: "dnsmasq".to_owned(),
            name: "DHCP & DNS server (dnsmasq)".to_owned(),
            verdict: Verdict::Pass,
            detail: "dnsmasq is installed for NetworkManager connection sharing.".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        }
    } else {
        Check {
            id: "dnsmasq".to_owned(),
            name: "DHCP & DNS server (dnsmasq)".to_owned(),
            verdict: Verdict::Fail,
            detail: "dnsmasq is not installed. NetworkManager needs dnsmasq-base to assign IP addresses and forward DNS to hotspot devices.".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: Some("Install dnsmasq-base (for example: sudo apt install dnsmasq-base).".to_owned()),
        }
    });

    // 3. Wi-Fi adapter & AP capability
    checks.push(match &facts.wifi_iface {
        None => Check {
            id: "wifi-ap".to_owned(),
            name: "Wi-Fi adapter & AP mode".to_owned(),
            verdict: Verdict::Fail,
            detail: "No Wi-Fi adapter was detected by NetworkManager.".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: Some("Connect a Wi-Fi adapter supported by Linux and verify it appears in 'nmcli device'.".to_owned()),
        },
        Some(iface) if !facts.wifi_caps.supports_ap => Check {
            id: "wifi-ap".to_owned(),
            name: "Wi-Fi adapter & AP mode".to_owned(),
            verdict: Verdict::Fail,
            detail: format!("Wi-Fi adapter {iface} does not report Access Point (AP) mode in 'iw phy'."),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: Some("Use a Wi-Fi adapter and Linux driver that support nl80211 AP mode.".to_owned()),
        },
        Some(iface) => Check {
            id: "wifi-ap".to_owned(),
            name: "Wi-Fi adapter & AP mode".to_owned(),
            verdict: Verdict::Pass,
            detail: format!("Wi-Fi adapter {iface} supports Access Point (AP) mode."),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        },
    });

    // 4. Wi-Fi radio & rfkill
    checks.push(if facts.rfkill.hard_blocked {
        Check {
            id: "rfkill".to_owned(),
            name: "Wi-Fi radio switch (rfkill)".to_owned(),
            verdict: Verdict::Fail,
            detail: "Wi-Fi is hardware-blocked by a physical switch or laptop airplane-mode key."
                .to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: Some(
                "Flip the physical Wi-Fi switch or press the keyboard airplane-mode key."
                    .to_owned(),
            ),
        }
    } else if facts.rfkill.soft_blocked {
        Check {
            id: "rfkill".to_owned(),
            name: "Wi-Fi radio switch (rfkill)".to_owned(),
            verdict: Verdict::Fail,
            detail: "Wi-Fi is software-blocked (rfkill soft block).".to_owned(),
            fix_label: Some("Unblock Wi-Fi radio".to_owned()),
            admin_verbs: vec!["unblock-wifi".to_owned()],
            manual_steps: Some("Run: sudo rfkill unblock wifi".to_owned()),
        }
    } else if facts.rfkill.wifi_present || facts.wifi_iface.is_some() {
        Check {
            id: "rfkill".to_owned(),
            name: "Wi-Fi radio switch (rfkill)".to_owned(),
            verdict: Verdict::Pass,
            detail: "Wi-Fi radio is not blocked.".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        }
    } else {
        Check {
            id: "rfkill".to_owned(),
            name: "Wi-Fi radio switch (rfkill)".to_owned(),
            verdict: Verdict::Skipped,
            detail: "No Wi-Fi rfkill switch was found.".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        }
    });

    // 5. Uplink & single-radio AP+STA concurrency
    let flags: Vec<u32> = facts
        .sources
        .iter()
        .map(|s| s.selection_flags(false))
        .collect();
    let best = pick_best_source(&flags).map(|i| &facts.sources[i]);
    checks.push(match best {
        None => Check {
            id: "uplink".to_owned(),
            name: "Internet uplink & concurrency".to_owned(),
            verdict: Verdict::Fail,
            detail: "No active internet connection is available to share.".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: Some("Connect to Ethernet, cellular, or Wi-Fi before turning on the hotspot.".to_owned()),
        },
        Some(src)
            if facts.wifi_iface.as_deref() == Some(src.device.as_str())
                && !facts.wifi_caps.concurrent_sta_ap =>
        {
            Check {
                id: "uplink".to_owned(),
                name: "Internet uplink & concurrency".to_owned(),
                verdict: Verdict::Warn,
                detail: format!(
                    "The internet uplink uses {} (Wi-Fi), and this driver does not advertise simultaneous managed + AP mode. Starting the hotspot may disconnect Wi-Fi internet.",
                    src.device
                ),
                fix_label: None,
                admin_verbs: Vec::new(),
                manual_steps: Some("Use Ethernet, USB tethering, or a second Wi-Fi adapter to share internet reliably.".to_owned()),
            }
        }
        Some(src) if src.metered => Check {
            id: "uplink".to_owned(),
            name: "Internet uplink & concurrency".to_owned(),
            verdict: Verdict::Warn,
            detail: format!(
                "The selected internet connection on {} is marked metered. Confirm data costs before sharing.",
                src.device
            ),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        },
        Some(src) => Check {
            id: "uplink".to_owned(),
            name: "Internet uplink & concurrency".to_owned(),
            verdict: Verdict::Pass,
            detail: format!("Active uplink ready on {}.", src.device),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        },
    });

    // 6. VPN routes
    checks.push(if facts.routes.vpn_default_or_split {
        Check {
            id: "vpn".to_owned(),
            name: "VPN routing".to_owned(),
            verdict: Verdict::Warn,
            detail: format!(
                "A VPN interface ({}) holds a default or split-default route. Hotspot clients may lose internet unless LAN/local sharing is allowed by the VPN.",
                facts.routes.vpn_interfaces.join(", ")
            ),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: Some("Enable local network sharing / split tunneling in your VPN client, or pause the VPN while sharing.".to_owned()),
        }
    } else if !facts.routes.vpn_interfaces.is_empty() {
        Check {
            id: "vpn".to_owned(),
            name: "VPN routing".to_owned(),
            verdict: Verdict::Warn,
            detail: format!(
                "VPN interface(s) detected ({}). Verify hotspot clients can reach external networks.",
                facts.routes.vpn_interfaces.join(", ")
            ),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        }
    } else {
        Check {
            id: "vpn".to_owned(),
            name: "VPN routing".to_owned(),
            verdict: Verdict::Pass,
            detail: "No conflicting VPN default routes detected.".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        }
    });

    // 7. Hotspot gateway subnet overlap (10.42.0.1/24)
    checks.push(if !facts.routes.gateway_overlap_cidrs.is_empty() {
        Check {
            id: "subnet-overlap".to_owned(),
            name: "Hotspot subnet overlap".to_owned(),
            verdict: Verdict::Fail,
            detail: format!(
                "Existing route(s) ({}) overlap the NetworkManager shared subnet ({}/24).",
                facts.routes.gateway_overlap_cidrs.join(", "),
                facts.gateway_ip
            ),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: Some("Disconnect the conflicting VPN or change the hotspot IPv4 address prefix in NetworkManager.".to_owned()),
        }
    } else {
        Check {
            id: "subnet-overlap".to_owned(),
            name: "Hotspot subnet overlap".to_owned(),
            verdict: Verdict::Pass,
            detail: format!("No routes conflict with {}/24.", facts.gateway_ip),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        }
    });

    // 8. Firewall (DHCP 67/udp, DNS 53, forwarding/NAT)
    let fw_blocked = facts.firewall.active
        && (facts.firewall.allows_dhcp == Some(false)
            || facts.firewall.allows_dns == Some(false)
            || facts.firewall.allows_forward == Some(false));
    checks.push(if !facts.firewall.active {
        Check {
            id: "firewall".to_owned(),
            name: "Firewall (DHCP, DNS & forwarding)".to_owned(),
            verdict: Verdict::Pass,
            detail: "No blocking host firewall rules detected for hotspot traffic.".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        }
    } else if fw_blocked {
        let can_auto_fix = matches!(
            facts.firewall.backend,
            FirewallBackend::Ufw | FirewallBackend::Firewalld
        );
        Check {
            id: "firewall".to_owned(),
            name: "Firewall (DHCP, DNS & forwarding)".to_owned(),
            verdict: Verdict::Fail,
            detail: "The active firewall appears to block DHCP (67/udp), DNS (53), or routed forwarding on the hotspot interface.".to_owned(),
            fix_label: if can_auto_fix {
                Some("Allow hotspot traffic in firewall".to_owned())
            } else {
                None
            },
            admin_verbs: if can_auto_fix {
                vec!["allow-hotspot-firewall".to_owned()]
            } else {
                Vec::new()
            },
            manual_steps: Some("Allow inbound UDP 67, TCP/UDP 53, and routed forwarding on your Wi-Fi hotspot interface.".to_owned()),
        }
    } else {
        Check {
            id: "firewall".to_owned(),
            name: "Firewall (DHCP, DNS & forwarding)".to_owned(),
            verdict: Verdict::Pass,
            detail: "Firewall permits hotspot DHCP, DNS, and forwarding.".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        }
    });

    // 9. Gateway DNS probe
    checks.push(if !facts.hotspot_on {
        Check {
            id: "dns-probe".to_owned(),
            name: "Hotspot DNS gateway".to_owned(),
            verdict: Verdict::Skipped,
            detail: "Turn the hotspot on to test DNS forwarding on the hotspot gateway.".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        }
    } else {
        match facts.dns_probe {
            Some(DnsProbeStatus::Ok) => Check {
                id: "dns-probe".to_owned(),
                name: "Hotspot DNS gateway".to_owned(),
                verdict: Verdict::Pass,
                detail: format!("Hotspot DNS gateway {} answered with a valid record.", facts.gateway_ip),
                fix_label: None,
                admin_verbs: Vec::new(),
                manual_steps: None,
            },
            Some(DnsProbeStatus::RefusedOrNoA) => Check {
                id: "dns-probe".to_owned(),
                name: "Hotspot DNS gateway".to_owned(),
                verdict: Verdict::Warn,
                detail: format!("Hotspot DNS gateway {} replied, but could not resolve a test name. Check upstream internet connectivity.", facts.gateway_ip),
                fix_label: None,
                admin_verbs: Vec::new(),
                manual_steps: None,
            },
            Some(DnsProbeStatus::NoReply) => Check {
                id: "dns-probe".to_owned(),
                name: "Hotspot DNS gateway".to_owned(),
                verdict: Verdict::Fail,
                detail: format!("No DNS reply from hotspot gateway {}. Check dnsmasq and firewall port 53.", facts.gateway_ip),
                fix_label: None,
                admin_verbs: Vec::new(),
                manual_steps: Some("Check 'journalctl -u NetworkManager' for dnsmasq errors and confirm UDP/TCP 53 is open.".to_owned()),
            },
            None => Check {
                id: "dns-probe".to_owned(),
                name: "Hotspot DNS gateway".to_owned(),
                verdict: Verdict::CantCheck,
                detail: "Could not probe the hotspot DNS gateway.".to_owned(),
                fix_label: None,
                admin_verbs: Vec::new(),
                manual_steps: None,
            },
        }
    });

    // 10. Wi-Fi band & WPA3 (SAE) capability
    let band_unsupported = (facts.configured_band == "5ghz" && !facts.wifi_caps.supports_5ghz)
        || (facts.configured_band == "6ghz" && !facts.wifi_caps.supports_6ghz);
    let sae_unsupported = facts.configured_sae && !facts.wifi_caps.supports_sae;
    checks.push(if facts.wifi_iface.is_none() {
        Check {
            id: "band-security".to_owned(),
            name: "Band & WPA3 capability".to_owned(),
            verdict: Verdict::Skipped,
            detail: "Skipped because no Wi-Fi adapter is present.".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        }
    } else if band_unsupported || sae_unsupported {
        let mut reasons = Vec::new();
        if band_unsupported {
            reasons.push(format!(
                "configured band ({}) is not listed as AP-usable by 'iw phy'",
                facts.configured_band
            ));
        }
        if sae_unsupported {
            reasons.push("WPA3 (SAE) is not advertised by this Wi-Fi driver".to_owned());
        }
        Check {
            id: "band-security".to_owned(),
            name: "Band & WPA3 capability".to_owned(),
            verdict: Verdict::Warn,
            detail: format!("Compatibility warning: {}.", reasons.join("; ")),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: Some(
                "Switch Band to Auto (or 2.4 GHz) and Security to WPA2 if devices fail to connect."
                    .to_owned(),
            ),
        }
    } else {
        Check {
            id: "band-security".to_owned(),
            name: "Band & WPA3 capability".to_owned(),
            verdict: Verdict::Pass,
            detail: "Selected band and security mode match Wi-Fi driver capabilities.".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        }
    });

    // 11. Wi-Fi power saving
    checks.push(match facts.power_save_on {
        Some(true) => Check {
            id: "power-save".to_owned(),
            name: "Wi-Fi power saving".to_owned(),
            verdict: Verdict::Warn,
            detail:
                "Wi-Fi power saving is enabled, which can drop idle hotspot devices or add latency."
                    .to_owned(),
            fix_label: Some("Disable Wi-Fi power saving".to_owned()),
            admin_verbs: vec!["disable-wifi-powersave".to_owned()],
            manual_steps: Some("Run: sudo iw dev <wifi-iface> set power_save off".to_owned()),
        },
        Some(false) => Check {
            id: "power-save".to_owned(),
            name: "Wi-Fi power saving".to_owned(),
            verdict: Verdict::Pass,
            detail: "Wi-Fi power saving is off.".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        },
        None => Check {
            id: "power-save".to_owned(),
            name: "Wi-Fi power saving".to_owned(),
            verdict: Verdict::CantCheck,
            detail: "Could not read Wi-Fi power saving state.".to_owned(),
            fix_label: None,
            admin_verbs: Vec::new(),
            manual_steps: None,
        },
    });

    checks
}

/// Deduplicates and canonically orders all admin repair verbs from failing/warning checks.
pub fn collect_fix_verbs(checks: &[Check]) -> Vec<String> {
    let order = |v: &str| match v {
        "unblock-wifi" => 0,
        "enable-nm" => 1,
        "disable-wifi-powersave" => 2,
        "allow-hotspot-firewall" => 3,
        _ => 9,
    };
    let mut verbs: Vec<String> = Vec::new();
    for c in checks {
        if c.verdict.is_problem() {
            for verb in &c.admin_verbs {
                if !verbs.contains(verb) {
                    verbs.push(verb.clone());
                }
            }
        }
    }
    verbs.sort_by_key(|v| order(v));
    verbs
}

pub fn format_report(checks: &[Check]) -> String {
    let mut out = String::new();
    for (i, c) in checks.iter().enumerate() {
        if i > 0 {
            out.push('\n');
        }
        out.push_str(c.verdict.label());
        out.push_str(": ");
        out.push_str(&c.name);
        out.push('\n');
        out.push_str(&c.detail);
        out.push('\n');
        if let Some(fix) = &c.fix_label {
            out.push_str("Fix offered: ");
            out.push_str(fix);
            out.push('\n');
        }
        if let Some(manual) = &c.manual_steps {
            out.push_str("Manual step: ");
            out.push_str(manual);
            out.push('\n');
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn diagnose_maps_fixable_issues_to_admin_verbs_in_order() {
        let facts = Facts {
            nm_installed: true,
            nm_running: false,
            dnsmasq_installed: false,
            wifi_iface: Some("wlp2s0".to_owned()),
            wifi_caps: WifiCapabilities {
                supports_ap: true,
                concurrent_sta_ap: false,
                supports_5ghz: false,
                supports_6ghz: false,
                supports_sae: false,
            },
            rfkill: RfkillStatus {
                wifi_present: true,
                soft_blocked: true,
                hard_blocked: false,
            },
            power_save_on: Some(true),
            sources: vec![Source {
                id: "HomeWiFi".to_owned(),
                device: "wlp2s0".to_owned(),
                physical: true,
                default: true,
                metered: false,
                online: true,
            }],
            hotspot_on: true,
            hotspot_ap_iface: Some("wlp2s0".to_owned()),
            gateway_ip: DEFAULT_GATEWAY.to_owned(),
            routes: RouteAnalysis {
                vpn_interfaces: vec!["wg0".to_owned()],
                vpn_default_or_split: true,
                gateway_overlap_cidrs: vec!["10.42.0.0/16".to_owned()],
            },
            firewall: FirewallStatus {
                backend: FirewallBackend::Ufw,
                active: true,
                allows_dhcp: Some(false),
                allows_dns: Some(false),
                allows_forward: Some(false),
            },
            dns_probe: Some(DnsProbeStatus::NoReply),
            configured_band: "5ghz".to_owned(),
            configured_sae: true,
        };

        let checks = run_diagnostics(&facts);
        assert_eq!(checks.len(), 11);
        let verbs = collect_fix_verbs(&checks);
        assert_eq!(
            verbs,
            vec![
                "unblock-wifi",
                "enable-nm",
                "disable-wifi-powersave",
                "allow-hotspot-firewall"
            ]
        );
        let by_id = |id: &str| checks.iter().find(|c| c.id == id).unwrap();
        assert_eq!(by_id("networkmanager").verdict, Verdict::Fail);
        assert_eq!(by_id("dnsmasq").verdict, Verdict::Fail);
        assert_eq!(by_id("rfkill").verdict, Verdict::Fail);
        assert_eq!(by_id("uplink").verdict, Verdict::Warn);
        assert_eq!(by_id("vpn").verdict, Verdict::Warn);
        assert_eq!(by_id("subnet-overlap").verdict, Verdict::Fail);
        assert_eq!(by_id("firewall").verdict, Verdict::Fail);
        assert_eq!(by_id("dns-probe").verdict, Verdict::Fail);
        assert_eq!(by_id("band-security").verdict, Verdict::Warn);
        assert_eq!(by_id("power-save").verdict, Verdict::Warn);
    }

    #[test]
    fn diagnose_all_healthy_produces_zero_fix_verbs() {
        let facts = Facts {
            nm_installed: true,
            nm_running: true,
            dnsmasq_installed: true,
            wifi_iface: Some("wlp2s0".to_owned()),
            wifi_caps: WifiCapabilities {
                supports_ap: true,
                concurrent_sta_ap: true,
                supports_5ghz: true,
                supports_6ghz: false,
                supports_sae: true,
            },
            rfkill: RfkillStatus {
                wifi_present: true,
                soft_blocked: false,
                hard_blocked: false,
            },
            power_save_on: Some(false),
            sources: vec![Source {
                id: "Wired".to_owned(),
                device: "eth0".to_owned(),
                physical: true,
                default: true,
                metered: false,
                online: true,
            }],
            hotspot_on: true,
            hotspot_ap_iface: Some("wlp2s0".to_owned()),
            gateway_ip: DEFAULT_GATEWAY.to_owned(),
            routes: RouteAnalysis::default(),
            firewall: FirewallStatus::default(),
            dns_probe: Some(DnsProbeStatus::Ok),
            configured_band: "5ghz".to_owned(),
            configured_sae: true,
        };
        let checks = run_diagnostics(&facts);
        assert!(collect_fix_verbs(&checks).is_empty());
        assert!(checks.iter().all(|c| c.verdict == Verdict::Pass));
    }
}
