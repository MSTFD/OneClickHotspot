use super::*;
use std::ptr::{null, null_mut};

fn dns_reply_matches(reply: &[u8], query: &[u8]) -> bool {
    dns_reply_status(reply, query) == 1
}

#[test]
fn abi_version_is_four() {
    assert_eq!(oh_abi_version(), 4);
}

#[test]
fn credentials_measure_utf8_bytes_and_printable_ascii() {
    for (ssid, pass, expected) in [
        ("", "password", 1),
        ("   ", "password", 1),
        ("My\0hotspot", "password", 1),
        ("My\nhotspot", "password", 1),
        ("My\rhotspot", "password", 1),
        ("My\thotspot", "password", 1),
        ("My\x7fhotspot", "password", 1),
        ("My\u{0085}hotspot", "password", 1),
        ("My\u{2028}hotspot", "password", 1),
        ("My\u{202e}hotspot", "password", 1),
        ("My\u{feff}hotspot", "password", 1),
        ("My hotspot", "password", 0),
        ("\u{65e5}\u{672c}", "password", 0),
        ("\u{1f4f6} Wifi", "password", 0),
        ("wifi", "short", 2),
        ("wifi", "caf\u{e9}12345", 2),
        ("wifi", "password\n", 2),
    ] {
        assert_eq!(
            validate_credentials(ssid, pass)
                .err()
                .map_or(0, |error| error as i32),
            expected
        );
        assert_eq!(
            unsafe {
                oh_validate(
                    ssid.as_ptr(),
                    ssid.len() as u32,
                    pass.as_ptr(),
                    pass.len() as u32,
                )
            },
            expected
        );
    }
    let long = "\u{65e5}".repeat(11);
    assert_eq!(
        unsafe { oh_validate(long.as_ptr(), long.len() as u32, b"password".as_ptr(), 8) },
        1
    );
    assert_eq!(
        unsafe { oh_validate(b"wifi".as_ptr(), 4, null(), 100_000) },
        2
    );
}

#[test]
fn wifi_payload_escapes_delimiters_and_preserves_unicode() {
    let mut output = [0; 200];
    let ssid = "Caf\u{e9};,";
    let pass = "a:b\\c\"d";
    let len = unsafe {
        oh_wifi_payload(
            ssid.as_ptr(),
            ssid.len() as u32,
            pass.as_ptr(),
            pass.len() as u32,
            0,
            output.as_mut_ptr(),
            output.len() as u32,
        )
    };
    assert_eq!(
        std::str::from_utf8(&output[..len as usize]).unwrap(),
        "WIFI:T:WPA;S:Caf\u{e9}\\;\\,;P:a\\:b\\\\c\\\"d;;"
    );
    let len = unsafe {
        oh_wifi_payload(
            ssid.as_ptr(),
            ssid.len() as u32,
            pass.as_ptr(),
            pass.len() as u32,
            1,
            output.as_mut_ptr(),
            output.len() as u32,
        )
    };
    assert!(
        std::str::from_utf8(&output[..len as usize])
            .unwrap()
            .starts_with("WIFI:T:SAE;S:")
    );
}

#[test]
fn bounded_outputs_leave_the_callers_tail_untouched() {
    let payload = b"WIFI:T:WPA;S:Example;P:password123;;";
    let mut output = vec![37; 200 * 200 * 4 + 16];
    let side = unsafe {
        oh_qr_render(
            payload.as_ptr(),
            payload.len() as u32,
            200,
            output.as_mut_ptr(),
            200 * 200 * 4,
        )
    } as usize;
    assert!((21..=200).contains(&side));
    assert!(output[side * side * 4..].iter().all(|v| *v == 37));
    assert!(output[..side * 4].iter().all(|v| *v == 255));
    assert!(
        output[..side * side * 4]
            .as_chunks::<4>()
            .0
            .iter()
            .all(|p| *p == [0, 0, 0, 255] || *p == [255, 255, 255, 255])
    );
}

#[test]
fn invalid_buffers_are_rejected_before_dereferencing() {
    assert_eq!(unsafe { oh_validate(null(), 8, null(), 8) }, INVALID);
    assert_eq!(
        unsafe { oh_qr_render(null(), 10, 200, null_mut(), 0) },
        INVALID
    );
    assert_eq!(
        unsafe { oh_qr_render(b"x".as_ptr(), 1, u32::MAX, null_mut(), 0) },
        INVALID
    );
    let mut output = [91; 4];
    assert_eq!(
        unsafe { oh_qr_render(b"x".as_ptr(), 1, 200, output.as_mut_ptr(), 4) },
        -122
    );
    assert_eq!(output, [91; 4]);
    assert_eq!(
        unsafe {
            oh_wifi_qr_render(
                null(),
                4,
                b"password".as_ptr(),
                8,
                0,
                200,
                output.as_mut_ptr(),
                4,
            )
        },
        INVALID
    );
    assert_eq!(
        unsafe {
            oh_wifi_qr_render(
                b"wifi".as_ptr(),
                4,
                b"password".as_ptr(),
                8,
                0,
                200,
                output.as_mut_ptr(),
                4,
            )
        },
        -122
    );
    assert_eq!(output, [91; 4]);
    assert_eq!(unsafe { oh_pick_source(null(), 2) }, INVALID);
    assert_eq!(unsafe { oh_pick_source(null(), 0) }, -1);
}

#[cfg(windows)]
#[test]
fn windows_exports_reject_null_buffers() {
    assert_eq!(unsafe { windows::oh_wifi_adapter(null_mut()) }, INVALID);
    assert_eq!(
        unsafe { windows::oh_hardware_guids(null_mut(), 0) },
        INVALID
    );
}

#[test]
fn source_choice_is_stable_and_prefers_online_user_choice_then_hardware() {
    for (flags, expected) in [
        (vec![0, 2, 4, 8], -1),
        (vec![1 | 4, 1 | 2], 1),
        (vec![1 | 2, 1 | 2 | 4], 1),
        (vec![1 | 8, 1 | 2 | 4], 0),
        (vec![1 | 2, 1 | 2], 0),
        (vec![8, 1], 1),
    ] {
        assert_eq!(pick_best_source(&flags), usize::try_from(expected).ok());
        assert_eq!(
            unsafe { oh_pick_source(flags.as_ptr(), flags.len() as u32) },
            expected
        );
    }
}

#[test]
fn subnet_validation_and_boundaries() {
    assert_eq!(
        cidr_overlaps_gateway("192.168.136.10/23", "192.168.137.1"),
        Ok(true)
    );
    assert_eq!(
        cidr_overlaps_gateway("192.168.136.10/24", "192.168.137.1"),
        Ok(false)
    );
    assert_eq!(
        cidr_overlaps_gateway("192.168.137.1/24", "192.168.137.1"),
        Ok(true)
    );
    assert_eq!(
        cidr_overlaps_gateway("1.2.3.4/0", "192.168.137.1"),
        Ok(true)
    );
    for invalid in [
        "x/24",
        "192.168.0.1/-1",
        "192.168.0.1/33",
        "1.2.3.4",
        "::1/24",
    ] {
        assert!(cidr_overlaps_gateway(invalid, "192.168.137.1").is_err());
    }
}

#[test]
fn dns_health_requires_a_matching_successful_nontruncated_answer() {
    let query = [7, 9, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, b'a', 0, 0, 1, 0, 1];
    let mut reply = query.to_vec();
    reply[2] = 0x81;
    reply[7] = 1;
    reply.extend_from_slice(&[0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 203, 0, 113, 1]);
    assert!(dns_reply_matches(&reply, &query));
    for length in 0..query.len() {
        assert!(!dns_reply_matches(&reply[..length], &query));
    }
    reply[0] ^= 1;
    assert!(!dns_reply_matches(&reply, &query));
    reply[0] ^= 1;
    reply[2] |= 2;
    assert!(!dns_reply_matches(&reply, &query));
    reply[2] &= !2;
    reply[3] = 2;
    assert!(!dns_reply_matches(&reply, &query));
    reply[3] = 0;
    reply[13] = b'b';
    assert!(!dns_reply_matches(&reply, &query));
}

#[cfg(windows)]
#[test]
fn wifi_adapters_are_judged_by_their_driver_and_working_ones_come_first() {
    use crate::windows::{Driver, rank, virtual_rank};
    let is_wifi = |if_type, medium, characteristics, listed, name: &str| {
        windows::is_wifi(
            &Driver {
                if_type,
                medium,
                characteristics,
                name: name.into(),
                ..Default::default()
            },
            listed,
        )
    };
    assert!(is_wifi(
        Some(71),
        Some(9),
        Some(0x84),
        false,
        "Realtek 8851BE"
    ));
    // Wi-Fi Direct's virtual adapter, a cellular modem named Wireless, and Ethernet.
    assert!(!is_wifi(
        Some(71),
        Some(9),
        Some(0x9),
        true,
        "Wi-Fi Direct Virtual Adapter"
    ));
    assert!(!is_wifi(
        Some(243),
        Some(8),
        Some(0x84),
        false,
        "Sierra Wireless EM7455"
    ));
    assert!(!is_wifi(
        Some(6),
        Some(14),
        Some(0x4),
        false,
        "Realtek PCIe GbE"
    ));
    // Drivers that don't say.
    assert!(is_wifi(None, None, Some(0x4), true, "Contoso Adapter"));
    assert!(is_wifi(None, None, None, false, "Contoso 802.11ac"));
    assert!(!is_wifi(
        None,
        None,
        None,
        false,
        "Contoso Bluetooth Wireless"
    ));
    assert!(is_wifi(None, Some(1), Some(4), false, "Contoso"));
    assert!(!is_wifi(None, None, Some(1), true, "Contoso Wi-Fi"));
    for (service, enumerator) in [("VWIFIMP", ""), ("bthpan", ""), ("", "root"), ("", "SWD")] {
        let mut device = Driver {
            name: "Wi-Fi".into(),
            service: service.into(),
            enumerator: enumerator.into(),
            ..Default::default()
        };
        assert!(!windows::is_wifi(&device, true));
        device.if_type = Some(71);
        assert!(!windows::is_wifi(&device, false));
    }
    assert!(rank(0, false, false) > rank(22, true, true));
    assert!(rank(0, true, false) > rank(0, false, false));
    assert!(rank(10, true, false) > rank(22, false, false));
    assert!(rank(0, true, true) > rank(0, true, false));
    assert!(virtual_rank(22) > virtual_rank(0));
}

#[test]
fn direct_wifi_qr_render_matches_two_step_and_scrubs_bytes() {
    let ssid = "Caf\u{e9};,";
    let pass = "a:b\\c\"d123";
    for sae in [0u32, 1u32] {
        let mut payload = [0u8; 256];
        let payload_len = unsafe {
            oh_wifi_payload(
                ssid.as_ptr(),
                ssid.len() as u32,
                pass.as_ptr(),
                pass.len() as u32,
                sae,
                payload.as_mut_ptr(),
                payload.len() as u32,
            )
        };
        assert!(payload_len > 0);
        let mut expected = vec![42u8; 200 * 200 * 4 + 16];
        let expected_side = unsafe {
            oh_qr_render(
                payload.as_ptr(),
                payload_len as u32,
                200,
                expected.as_mut_ptr(),
                200 * 200 * 4,
            )
        };
        let mut direct = vec![42u8; 200 * 200 * 4 + 16];
        let direct_side = unsafe {
            oh_wifi_qr_render(
                ssid.as_ptr(),
                ssid.len() as u32,
                pass.as_ptr(),
                pass.len() as u32,
                sae,
                200,
                direct.as_mut_ptr(),
                200 * 200 * 4,
            )
        };
        assert_eq!(direct_side, expected_side);
        assert_eq!(direct, expected);
        assert_eq!(
            wifi_qr_payload(ssid, pass, sae != 0).as_bytes(),
            &payload[..payload_len as usize]
        );
        let (side, image) = render_wifi_qr_bgra(ssid, pass, sae != 0, 200).unwrap();
        assert_eq!(side as i32, direct_side);
        assert_eq!(image, direct[..side as usize * side as usize * 4]);
        let (modules, dark) = render_wifi_qr_modules(ssid, pass, sae != 0).unwrap();
        assert_eq!(dark.len(), modules * modules);
        assert!(dark[4 * modules + 4]);
        let scale = side as usize / modules;
        for (i, &black) in dark.iter().enumerate() {
            let (x, y) = (i % modules, i / modules);
            if x < 4 || y < 4 || x >= modules - 4 || y >= modules - 4 {
                assert!(!black);
            }
            let offset = (y * scale * side as usize + x * scale) * 4;
            assert_eq!(black, image[offset] == 0);
        }
    }

    let mut sensitive = b"super-secret-passphrase".to_vec();
    scrub(&mut sensitive);
    assert!(sensitive.iter().all(|b| *b == 0));
}

#[cfg(windows)]
#[test]
fn copy_text_keeps_surrogate_pairs_whole_and_always_terminates() {
    use crate::windows::copy_text;
    // U+1F4F6 is the pair D83D DCF6: it fits only with room for the terminator too.
    let mut short = [0xffff_u16; 3];
    copy_text(&mut short, "a\u{1f4f6}");
    assert_eq!(short, [0x61, 0, 0xffff]);
    let mut exact = [0xffff_u16; 4];
    copy_text(&mut exact, "a\u{1f4f6}");
    assert_eq!(exact, [0x61, 0xd83d, 0xdcf6, 0]);
    let mut pair_only = [0xffff_u16; 2];
    copy_text(&mut pair_only, "\u{1f4f6}");
    assert_eq!(pair_only, [0, 0xffff]);
    let mut one = [0xffff_u16; 1];
    copy_text(&mut one, "abc");
    assert_eq!(one, [0]);
    let mut none: [u16; 0] = [];
    copy_text(&mut none, "abc");
}

#[test]
fn band_of_rejects_frequencies_outside_wifi() {
    for kilohertz in [0, 1, 2_399_999, 7_200_001, u32::MAX] {
        assert_eq!(band_of_khz(kilohertz), WifiBand::Unknown);
        assert_eq!(oh_band_of(kilohertz), 0, "{kilohertz}");
    }
    for (kilohertz, band) in [
        (2_400_000, 24),
        (2_450_000, 24),
        (2_999_999, 24),
        (5_180_000, 5),
        (5_924_999, 5),
        (5_925_000, 6),
        (5_955_000, 6),
        (7_200_000, 6),
    ] {
        assert_eq!(oh_band_of(kilohertz), band, "{kilohertz}");
        assert_eq!(band_of_khz(kilohertz) as i32, band);
    }
}

#[test]
fn invalid_gateway_and_qr_requests_fail_without_network_io() {
    assert_eq!(probe_dns_gateway("not an IP", 100), DnsProbeStatus::NoReply);
    assert_eq!(
        render_wifi_qr_bgra("net", "password", false, 0),
        Err(INVALID)
    );
    assert_eq!(
        render_wifi_qr_modules(&"x".repeat(1025), "password", true),
        Err(INVALID)
    );
    let (modules, _) = render_wifi_qr_modules("net", "password", false).unwrap();
    assert_eq!(
        render_wifi_qr_bgra("net", "password", false, 1).unwrap().0 as usize,
        modules
    );
}

#[test]
fn password_generation_rejects_the_unused_value_and_has_bounded_output() {
    let mut bytes = std::array::from_fn(|i| 224 + i as u8);
    let mut out = [42; 20];
    assert_eq!(PASSWORD_ALPHABET.len(), 31);
    assert_eq!(
        password_from_random16(&bytes).unwrap(),
        "abcd-efgh-jkmn-pqrs"
    );
    unsafe {
        assert_eq!(
            oh_generate_password(null(), 16, out.as_mut_ptr(), 20),
            INVALID
        );
        assert_eq!(
            oh_generate_password(bytes.as_ptr(), 15, out.as_mut_ptr(), 20),
            INVALID
        );
        assert_eq!(
            oh_generate_password(bytes.as_ptr(), 16, null_mut(), 20),
            INVALID
        );
        assert_eq!(
            oh_generate_password(bytes.as_ptr(), 16, out.as_mut_ptr(), 18),
            TOO_SMALL
        );
        bytes[15] = 255;
        assert_eq!(password_from_random16(&bytes), None);
        assert_eq!(
            oh_generate_password(bytes.as_ptr(), 16, out.as_mut_ptr(), 20),
            -2
        );
        assert_eq!(out, [42; 20]);
        bytes[15] = 30;
        assert_eq!(
            oh_generate_password(bytes.as_ptr(), 16, out.as_mut_ptr(), 19),
            19
        );
        assert_eq!(&out, b"abcd-efgh-jkmn-pqr9*");
    }
}

#[test]
fn display_names_strip_controls_and_limit_whole_utf16_pairs() {
    let raw = " \u{202e}a\t\0b\u{0085}\u{200b}\u{2028}\u{2029}\u{feff}\u{e0001}\u{a0}  é ";
    assert_eq!(sanitize_display_name(raw), "ab é");
    let base = "x".repeat(63);
    assert_eq!(sanitize_display_name(&format!("{base}📶")), base);
    assert_eq!(sanitize_display_name(&format!("{base} y")), base);
    let pair = format!("{}📶", "x".repeat(62));
    assert_eq!(sanitize_display_name(&format!("{pair}z")), pair);
    let mut out = [42; 6];
    unsafe {
        assert_eq!(oh_sanitize_name(null(), 0, out.as_mut_ptr(), 6), 0);
        assert_eq!(oh_sanitize_name(null(), 1, out.as_mut_ptr(), 6), INVALID);
        assert_eq!(
            oh_sanitize_name([255].as_ptr(), 1, out.as_mut_ptr(), 6),
            INVALID
        );
        assert_eq!(
            oh_sanitize_name(raw.as_ptr(), raw.len() as u32, null_mut(), 6),
            INVALID
        );
        assert_eq!(
            oh_sanitize_name(raw.as_ptr(), raw.len() as u32, out.as_mut_ptr(), 4),
            TOO_SMALL
        );
        assert_eq!(out, [42; 6]);
        assert_eq!(
            oh_sanitize_name(raw.as_ptr(), raw.len() as u32, out.as_mut_ptr(), 5),
            5
        );
        assert_eq!(&out, "ab é*".as_bytes());
    }
}

#[test]
fn support_redaction_keeps_times_versions_and_guid_suffixes() {
    let unchanged = "2026-12-10 07:53:12 driver version 23.40.0.4 {4d36e972-e325-11ce-bfc1-08002be10318} 256.2.3.4";
    assert_eq!(redact_support_text(unchanged, &[]), unchanged);
    for (values, replacement) in [
        (
            "aa-bB:cc-DD:eE-FF aabbccddeeff abcd.abcd.abcd aa:bb:cc:00:11:22 AA-BB-CC-00-11-22",
            "[MAC address]",
        ),
        (
            "192.168.137.23 255.0.00.1 ١٠.٢٠.٣٠.٤٠ 1٩٢.1٦٨.١.١",
            "[IPv4 address]",
        ),
        (
            ":: a::b%scope a:b:c:d fe80::1c2b:3d4e:5f60:7182%12 2001:db8:85a3:0:0:8a2e:370:7334 ::1",
            "[IPv6 address]",
        ),
    ] {
        for value in values.split_whitespace() {
            assert_eq!(redact_support_text(value, &[]), replacement, "{value}");
        }
    }
}

#[test]
fn support_secrets_are_literal_and_names_respect_word_edges() {
    assert_eq!(
        redact_support_text(
            "myCorpGuest Corp corp 1.2.3.4",
            &["Corp", "CorpGuest", "Corp", ""]
        ),
        "my[password] [password] corp [IPv4 address]"
    );
    assert_eq!(
        redact_support_text_with_names(
            "Home Home WiFi Homework x(Home)!y (Café)+ 09:00:00 ::1",
            &["Home", "(Home)!", "Home WiFi", "(Café)+", "Home", ""],
            "09:00:00"
        ),
        "[network name] [network name] Homework x[network name]y [network name] [password] [IPv6 address]"
    );
}

#[test]
fn dns_reply_may_change_the_name_case_but_nothing_else() {
    let query = [
        7, 9, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 2, b'A', b'b', 0, 0, 1, 0, 1,
    ];
    let mut reply = query.to_vec();
    reply[2] = 0x81;
    reply[7] = 1;
    reply[13] = b'a';
    reply[14] = b'B';
    reply.extend_from_slice(&[0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 203, 0, 113, 1]);
    assert!(dns_reply_matches(&reply, &query));
    let changes: [(usize, u8); 7] = [
        (2, 0x83),  // TC=1
        (2, 0x01),  // not a response
        (3, 3),     // RCODE NXDOMAIN
        (7, 0),     // ANCOUNT 0
        (17, 0x1c), // QTYPE AAAA
        (19, 3),    // QCLASS CH
        (14, b'c'), // another name
    ];
    for (index, value) in changes {
        let mut changed = reply.clone();
        changed[index] = value;
        assert!(!dns_reply_matches(&changed, &query), "byte {index}");
    }
    // A query too short to hold a header, a name and its type and class.
    assert!(!dns_reply_matches(&reply[..15], &query[..15]));
    assert!(!dns_reply_matches(&reply, &query[..15]));
}

#[test]
fn dns_reply_validates_answer_records_and_compression_pointers() {
    let query = [7, 9, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, b'a', 0, 0, 1, 0, 1];
    // Header + question with ANCOUNT=1 but no answer bytes.
    let mut header_only = query.to_vec();
    header_only[2] = 0x81;
    header_only[7] = 1;
    assert!(!dns_reply_matches(&header_only, &query));

    // Valid CNAME + IN A chain (ANCOUNT=2).
    let mut cname_and_a = header_only.clone();
    cname_and_a[7] = 2;
    let cname_target_offset = cname_and_a.len() + 12;
    cname_and_a.extend_from_slice(&[
        0xc0, 0x0c, 0, 5, 0, 1, 0, 0, 0, 60, 0, 3, // CNAME header, rdlen=3
        1, b'c', 0, // target: c.
    ]);
    cname_and_a.extend_from_slice(&[
        0xc0,
        cname_target_offset as u8,
        0,
        1,
        0,
        1,
        0,
        0,
        0,
        60,
        0,
        4,
        203,
        0,
        113,
        2,
    ]);
    assert!(dns_reply_matches(&cname_and_a, &query));

    // CNAME-only response (ANCOUNT=1, no IN A record) must fail.
    let mut cname_only = header_only.clone();
    cname_only.extend_from_slice(&[0xc0, 0x0c, 0, 5, 0, 1, 0, 0, 0, 60, 0, 3, 1, b'c', 0]);
    assert!(!dns_reply_matches(&cname_only, &query));
    assert_eq!(dns_reply_status(&cname_only, &query), 2);

    // Truncated answer header and truncated RDATA.
    let mut valid_a = header_only.clone();
    valid_a.extend_from_slice(&[0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 203, 0, 113, 1]);
    assert!(dns_reply_matches(&valid_a, &query));
    for truncated in query.len()..valid_a.len() {
        assert!(!dns_reply_matches(&valid_a[..truncated], &query));
    }

    // Wrong IN A rdlen (e.g. 2 instead of 4).
    let mut short_a = header_only.clone();
    short_a.extend_from_slice(&[0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 60, 0, 2, 203, 0]);
    assert!(!dns_reply_matches(&short_a, &query));

    // Invalid compression pointers: header (<12), self/forward loop, out-of-bounds, reserved tag.
    for bad_name in [
        [0xc0, 0x00],
        [0xc0, query.len() as u8],
        [0xc0, 0xff],
        [0x40, 0x00],
    ] {
        let mut bad = header_only.clone();
        bad.extend_from_slice(&bad_name);
        bad.extend_from_slice(&[0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 203, 0, 113, 1]);
        assert!(!dns_reply_matches(&bad, &query));
    }

    // Corrupt CNAME target pointer pointing into DNS header.
    let mut bad_cname = header_only;
    bad_cname.extend_from_slice(&[0xc0, 0x0c, 0, 5, 0, 1, 0, 0, 0, 60, 0, 2, 0xc0, 0x04]);
    assert!(!dns_reply_matches(&bad_cname, &query));
}

#[test]
fn unaligned_pointers_are_rejected_before_use() {
    let mut words = [0_u64; 512];
    let odd = unsafe { words.as_mut_ptr().cast::<u8>().add(1) };
    assert_eq!(unsafe { oh_pick_source(odd.cast::<u32>(), 2) }, INVALID);
}

#[cfg(windows)]
#[test]
fn windows_exports_reject_unaligned_pointers() {
    let mut words = [0_u64; 512];
    let odd = unsafe { words.as_mut_ptr().cast::<u8>().add(1) };
    assert_eq!(
        unsafe { windows::oh_hardware_guids(odd.cast(), 4) },
        INVALID
    );
    let name: Vec<u16> = "wlansvc".encode_utf16().collect();
    assert_eq!(
        unsafe { windows::oh_service(name.as_ptr(), name.len() as u32, odd.cast()) },
        INVALID
    );
    let mut service = windows::Service::default();
    assert_eq!(
        unsafe { windows::oh_service(odd.cast::<u16>(), 7, &mut service) },
        INVALID
    );
    assert_eq!(unsafe { windows::oh_wifi_adapter(odd.cast()) }, INVALID);
    let gateway = b"192.168.137.1";
    assert_eq!(
        unsafe { windows::oh_neighbors(gateway.as_ptr(), gateway.len() as u32, odd.cast(), 4) },
        INVALID
    );
    assert_eq!(unsafe { windows::oh_wlan_frequency(odd.cast()) }, INVALID);
    assert_eq!(unsafe { windows::oh_adapter_kinds(odd.cast(), 1) }, INVALID);
    assert_eq!(
        unsafe { windows::oh_virtual_wifi_adapter(odd.cast()) },
        INVALID
    );
    // Byte strings have alignment 1. Check an invalid IPv4 slice at the odd address.
    assert_eq!(unsafe { windows::oh_vpn_routes(odd, 1) }, INVALID);
    assert_eq!(
        unsafe { windows::oh_service_set_start(odd.cast(), 1, 2) },
        INVALID
    );
    assert_eq!(unsafe { windows::oh_service_stop(odd.cast(), 1) }, INVALID);
    assert_eq!(
        unsafe { windows::oh_device_change(odd.cast(), 1, 1) },
        INVALID
    );
}

#[cfg(windows)]
#[test]
fn admin_exports_reject_invalid_arguments_without_opening_any_handles() {
    use windows::{oh_device_change, oh_service_set_start, oh_service_stop};
    let mut nul = [0u16; 513];
    nul[..3].copy_from_slice(&[65, 0, 66]);
    let space = [32u16, 9];
    unsafe {
        for (p, n) in [
            (null(), 1),
            (nul.as_ptr(), 0),
            (nul.as_ptr(), 3),
            (nul.as_ptr(), 513),
        ] {
            assert_eq!(oh_service_set_start(p, n, 3), INVALID);
            assert_eq!(oh_service_stop(p, n), INVALID);
            assert_eq!(oh_device_change(p, n, 0), INVALID);
        }
        assert_eq!(oh_device_change(space.as_ptr(), 2, 1), INVALID);
        assert_eq!(oh_device_change(nul.as_ptr(), 1, 2), INVALID);
        assert_eq!(oh_service_set_start(nul.as_ptr(), 1, 4), INVALID);
        assert_eq!(oh_service_stop(nul.as_ptr(), 257), INVALID);
    }
}

#[cfg(windows)]
#[test]
fn adapter_kinds_use_driver_identity_and_exclude_virtual_hardware() {
    use windows::{Driver, classify_adapter, copy_text};
    use windows_sys::Win32::NetworkManagement::IpHelper::MIB_IF_ROW2;
    let mut row = MIB_IF_ROW2::default();
    row.InterfaceAndOperStatusFlags._bitfield = 1;
    let mut driver = Driver::default();
    for t in [6, 71, 243, 244] {
        row.Type = t;
        assert_eq!(classify_adapter(&row, &driver), (1, 1));
    }
    for t in [23, 53, 131] {
        row.Type = t;
        assert_eq!(classify_adapter(&row, &driver), (5, 8));
    }
    row.Type = 6;
    row.InterfaceAndOperStatusFlags._bitfield = 3;
    assert_eq!(classify_adapter(&row, &driver), (0, 0));
    row.InterfaceAndOperStatusFlags._bitfield = 1;
    driver.matching_id = "ROOT\\tap0901".into();
    assert_eq!(classify_adapter(&row, &driver), (5, 8));
    driver.matching_id.clear();
    row.TunnelType = 1;
    assert_eq!(classify_adapter(&row, &driver), (5, 8));
    row.TunnelType = 0;
    driver.characteristics = Some(1);
    assert_eq!(classify_adapter(&row, &driver), (0, 0));
    driver.characteristics = Some(4);
    for enumerator in ["ROOT", "swd"] {
        driver.enumerator = enumerator.into();
        assert_eq!(classify_adapter(&row, &driver), (0, 0));
    }
    for service in [
        "Wintun",
        "WireGuard",
        "tailscale",
        "tap0901",
        "zttap",
        "ZeroTier",
        "OpenVPN",
        "AnyConnect",
        "GlobalProtect",
        "NordLynx",
        "Mullvad",
        "ProtonVPN",
        "CloudflareWarp",
        "FortiClient",
    ] {
        driver.service = service.into();
        assert_eq!(classify_adapter(&row, &driver), (5, 8), "{service}");
    }
    for service in ["BthPan", "RNDISMP6", "UsbNcm", "AppleNet", "netaapl64"] {
        driver.service = service.into();
        assert_eq!(classify_adapter(&row, &driver), (2, 1));
    }
    driver.service = "VMS_MP".into();
    copy_text(&mut row.Alias, "vEthernet (Production)");
    assert_eq!(classify_adapter(&row, &driver), (3, 1));
    for name in [
        "WSL",
        "Default Switch",
        "Internal",
        "NAT",
        "WinNAT",
        "Docker",
    ] {
        copy_text(&mut row.Alias, &format!("vEthernet ({name})"));
        assert_eq!(classify_adapter(&row, &driver), (4, 4));
    }
    driver.service.clear();
    for name in ["VMnet8", "VirtualBox Host-Only Ethernet Adapter"] {
        copy_text(&mut row.Alias, name);
        assert_eq!(classify_adapter(&row, &driver), (4, 4));
    }
    copy_text(&mut row.Alias, "");
    driver.service = "vWiFiMP".into();
    assert_eq!(classify_adapter(&row, &driver), (6, 2));
    row.Type = 71;
    row.InterfaceAndOperStatusFlags._bitfield = 0;
    assert_eq!(classify_adapter(&row, &Driver::default()), (6, 2));
}

#[cfg(windows)]
#[test]
fn vpn_routes_compare_metrics_and_require_both_halves_on_one_interface() {
    use windows::{Route, vpn_route_flags};
    let gateway = Ipv4Addr::new(192, 168, 137, 1);
    let route = |address: &str, prefix, metric, vpn_index| Route {
        network: address.parse().unwrap(),
        prefix,
        metric,
        vpn_index,
    };
    let default = |metric, index| route("0.0.0.0", 0, metric, index);
    let vpn = Some(5);
    assert_eq!(vpn_route_flags(gateway, []), 0);
    assert_eq!(
        vpn_route_flags(gateway, [default(20, vpn), default(5, None)]),
        0
    );
    assert_eq!(
        vpn_route_flags(gateway, [default(20, None), default(5, vpn)]),
        1
    );
    assert_eq!(
        vpn_route_flags(gateway, [default(5, vpn), default(5, None)]),
        1
    );
    let low = || route("0.0.0.0", 1, 10, vpn);
    let high = |id| route("128.0.0.0", 1, 10, id);
    assert_eq!(vpn_route_flags(gateway, [low(), high(Some(9))]), 0);
    assert_eq!(vpn_route_flags(gateway, [low(), high(None)]), 0);
    assert_eq!(
        vpn_route_flags(gateway, [low(), high(vpn), default(1, None)]),
        1
    );
    for (network, prefix, flags) in [
        ("192.168.136.0", 23, 2),
        ("192.168.136.0", 24, 0),
        ("192.168.137.128", 25, 2),
        ("192.168.137.254", 32, 2),
        ("192.0.0.0", 2, 2),
        ("192.168.137.1", 33, 0),
    ] {
        assert_eq!(
            vpn_route_flags(gateway, [route(network, prefix, 10, vpn)]),
            flags
        );
        assert_eq!(
            vpn_route_flags(gateway, [route(network, prefix, 10, None)]),
            0
        );
        assert_eq!(
            vpn_route_flags(gateway, [route(network, prefix, 10, vpn), default(1, vpn)]),
            flags | 1
        );
    }
    for bad in [b"::1".as_slice(), b"192.168.1.256", b"\xff", &[0; 65]] {
        assert_eq!(
            unsafe { windows::oh_vpn_routes(bad.as_ptr(), bad.len() as u32) },
            INVALID
        );
    }
}

#[test]
fn dns_separates_invalid_packets_negative_replies_and_sinkholes() {
    let query = [7, 9, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, b'a', 0, 0, 1, 0, 1];
    let mut reply = query.to_vec();
    reply[2] = 0x81;
    for code in [0, 2, 3, 5] {
        reply[3] = code;
        assert_eq!(dns_reply_status(&reply, &query), 2);
        for i in [0, 2, 13] {
            let mut wrong = reply.clone();
            wrong[i] ^= 2;
            assert_eq!(dns_reply_status(&wrong, &query), 0);
        }
    }
    reply[7] = 1;
    assert_eq!(dns_reply_status(&reply, &query), 0);
    reply[3] = 0;
    reply.extend_from_slice(&[0xc0, 12, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 0, 0, 0, 0]);
    assert_eq!(dns_reply_status(&reply, &query), 2);
    *reply.last_mut().unwrap() = 1;
    assert_eq!(dns_reply_status(&reply, &query), 1);
    reply[9] = 1;
    assert_eq!(dns_reply_status(&reply, &query), 0);

    let mut overlong = query.to_vec();
    overlong[2] = 0x81;
    overlong[7] = 1;
    for _ in 0..4 {
        overlong.push(63);
        overlong.extend_from_slice(&[b'x'; 63]);
    }
    overlong.extend_from_slice(&[0, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 203, 0, 113, 1]);
    assert_eq!(dns_reply_status(&overlong, &query), 0);
}

#[test]
fn dns_retries_only_negative_responses_and_retains_proof_of_reachability() {
    for (first, second, expected) in [(0, 1, 0), (1, 0, 1), (2, 1, 1), (2, 0, 2), (2, 2, 2)] {
        let mut hosts = Vec::new();
        let result = dns_with_fallback(|host| {
            hosts.push(host.to_owned());
            if hosts.len() == 1 { first } else { second }
        });
        assert_eq!(result, expected);
        assert_eq!(hosts[0], "www.msftconnecttest.com");
        assert_eq!(hosts.len(), if first == 2 { 2 } else { 1 });
        if first == 2 {
            assert_eq!(hosts[1], "example.com");
        }
    }
}

#[cfg(windows)]
#[test]
fn channel_fallback_uses_khz_and_does_not_infer_six_ghz_from_he_alone() {
    use windows::channel_frequency_khz;
    for (ch, phy, expected) in [
        (0, 0, 0),
        (1, 0, 2_412_000),
        (13, 10, 2_472_000),
        (14, 0, 2_484_000),
        (15, 0, 0),
        (36, 8, 5_180_000),
        (177, 10, 5_885_000),
        (181, 8, 0),
        (181, 10, 6_855_000),
        (233, 11, 7_115_000),
        (u32::MAX, 0, 0),
    ] {
        assert_eq!(channel_frequency_khz(ch, phy), expected);
    }
}

#[cfg(windows)]
#[test]
fn neighbor_selection_prefers_subnet_then_reachability_and_deduplicates_mac() {
    use windows::{best_neighbors, neighbor_priority};
    use windows_sys::Win32::{NetworkManagement::IpHelper::MIB_IPNET_ROW2, Networking::WinSock::*};
    assert_eq!(neighbor_priority(true, NlnsUnreachable), 0);
    assert_eq!(neighbor_priority(true, NlnsIncomplete), 0);
    assert!(neighbor_priority(true, NlnsPermanent) > neighbor_priority(false, NlnsReachable));
    assert!(neighbor_priority(true, NlnsReachable) > neighbor_priority(true, NlnsDelay));
    assert_eq!(
        neighbor_priority(true, NlnsDelay),
        neighbor_priority(true, NlnsProbe)
    );
    assert!(neighbor_priority(true, NlnsProbe) > neighbor_priority(true, NlnsStale));
    assert!(neighbor_priority(true, NlnsStale) > neighbor_priority(true, NlnsPermanent));
    let address = |subnet, host| u32::from_ne_bytes([192, 168, subnet, host]);
    let row = |index, subnet, host, state, len| {
        let mut row = MIB_IPNET_ROW2 {
            InterfaceIndex: index,
            PhysicalAddressLength: len,
            State: state,
            ..Default::default()
        };
        row.Address.Ipv4.sin_family = AF_INET;
        row.Address.Ipv4.sin_addr.S_un.S_addr = address(subnet, host);
        row.PhysicalAddress[..6].copy_from_slice(&[1, 2, 3, 4, 5, 6]);
        row
    };
    let mut rows = [
        row(4, 137, 2, NlnsStale, 6),
        row(4, 1, 2, NlnsReachable, 6),
        row(4, 137, 3, NlnsDelay, 6),
        row(4, 137, 1, NlnsReachable, 6),
        row(4, 137, 4, NlnsReachable, 8),
        row(5, 137, 5, NlnsReachable, 6),
        row(4, 137, 6, NlnsIncomplete, 6),
    ];
    for _ in 0..2 {
        let selected = best_neighbors(&rows, 4, address(137, 1));
        assert_eq!(selected.len(), 1);
        assert_eq!(selected[&0x060504030201].1, address(137, 3));
        rows.reverse();
    }
}

#[cfg(windows)]
#[test]
fn guid_text_is_36_lowercase_hex_characters_in_field_order() {
    use crate::windows::guid_text;
    use windows_sys::core::GUID;
    for (data1, data2, data3, data4, expected) in [
        (0, 0, 0, [0; 8], "00000000-0000-0000-0000-000000000000"),
        (
            u32::MAX,
            u16::MAX,
            u16::MAX,
            [0xff; 8],
            "ffffffff-ffff-ffff-ffff-ffffffffffff",
        ),
        (
            0x0123_4567,
            0x89ab,
            0xcdef,
            [0x10, 0x32, 0x54, 0x76, 0x98, 0xba, 0xdc, 0xfe],
            "01234567-89ab-cdef-1032-547698badcfe",
        ),
        // Small values keep their leading zeros in every field.
        (
            1,
            2,
            3,
            [4, 5, 6, 7, 8, 9, 10, 11],
            "00000001-0002-0003-0405-060708090a0b",
        ),
    ] {
        let text = guid_text(&GUID {
            data1,
            data2,
            data3,
            data4,
        });
        assert_eq!(text, expected);
        assert_eq!(text.len(), 36);
    }
}

#[cfg(windows)]
#[test]
fn driver_date_is_zero_padded_or_empty_when_too_wide() {
    use crate::windows::format_driver_date;
    for (year, month, day, expected) in [
        (2026, 1, 2, "2026-01-02"),
        (2026, 12, 31, "2026-12-31"),
        (0, 0, 0, "0000-00-00"),
        (1999, 9, 9, "1999-09-09"),
        (9999, 99, 99, "9999-99-99"),
        (10000, 1, 1, ""),
        (2026, 100, 1, ""),
        (2026, 1, 100, ""),
        (u16::MAX, 1, 1, ""),
        (2026, u16::MAX, 1, ""),
        (2026, 1, u16::MAX, ""),
    ] {
        assert_eq!(
            format_driver_date(year, month, day),
            expected,
            "{year} {month} {day}"
        );
    }
}

// Independent cross-model checks of 77981d7: exact boundaries, not samples.

#[test]
fn cross_ssid_limit_counts_utf8_bytes_at_exactly_32() {
    let three = "\u{65e5}"; // 3 UTF-8 bytes, 1 UTF-16 unit
    let four = "\u{1f4f6}"; // 4 UTF-8 bytes, 2 UTF-16 units
    let cases = [
        (format!("{}{three}", "a".repeat(29)), Ok(())),
        (
            format!("{}{three}", "a".repeat(30)),
            Err(CredentialError::InvalidSsid),
        ),
        (format!("{}{four}", "a".repeat(28)), Ok(())),
        (
            format!("{}{four}", "a".repeat(29)),
            Err(CredentialError::InvalidSsid),
        ),
        ("a".repeat(32), Ok(())),
        ("a".repeat(33), Err(CredentialError::InvalidSsid)),
        // Eight 4-byte characters fill 32 bytes while staying well under 32 chars.
        (four.repeat(8), Ok(())),
        (four.repeat(8) + "a", Err(CredentialError::InvalidSsid)),
    ];
    for (ssid, expected) in cases {
        assert_eq!(validate_credentials(&ssid, "password"), expected, "{ssid}");
        let code =
            unsafe { oh_validate(ssid.as_ptr(), ssid.len() as u32, b"password".as_ptr(), 8) };
        assert_eq!(code, expected.map_or_else(|e| e as i32, |()| 0), "{ssid}");
    }
}

#[test]
fn cross_every_bidi_and_line_control_is_refused_but_visible_text_is_not() {
    let refused = [
        '\u{061c}', '\u{200e}', '\u{200f}', '\u{2028}', '\u{2029}', '\u{202a}', '\u{202b}',
        '\u{202c}', '\u{202d}', '\u{202e}', '\u{2066}', '\u{2067}', '\u{2068}', '\u{2069}',
        '\u{feff}', '\u{0000}', '\u{001f}', '\u{007f}', '\u{0080}', '\u{009f}',
    ];
    for c in refused {
        for ssid in [format!("{c}net"), format!("net{c}"), format!("n{c}et")] {
            assert_eq!(
                validate_credentials(&ssid, "password"),
                Err(CredentialError::InvalidSsid),
                "U+{:04X}",
                c as u32
            );
        }
    }
    // Neighbours of the refused ranges stay valid.
    for c in [
        '\u{2065}', '\u{206a}', '\u{2027}', '\u{202f}', '\u{00a0}', '\u{00e9}',
    ] {
        assert_eq!(validate_credentials(&format!("n{c}t"), "password"), Ok(()));
    }
}

#[test]
fn cross_passphrase_is_exactly_printable_ascii_8_to_63_bytes() {
    for byte in 0u8..=255 {
        let pass = [b'a', b'a', b'a', b'a', b'a', b'a', b'a', byte];
        let ok = (32..=126).contains(&byte);
        let code = unsafe { oh_validate(b"net".as_ptr(), 3, pass.as_ptr(), 8) };
        assert_eq!(code, if ok { 0 } else { 2 }, "byte {byte}");
        if let Ok(text) = std::str::from_utf8(&pass) {
            assert_eq!(validate_credentials("net", text).is_ok(), ok, "byte {byte}");
        }
    }
    for (len, ok) in [(7, false), (8, true), (63, true), (64, false)] {
        let pass = " ~".repeat(32)[..len].to_owned();
        assert_eq!(validate_credentials("net", &pass).is_ok(), ok, "len {len}");
    }
    // Eight characters but sixteen bytes: still refused, as Windows counts bytes.
    assert_eq!(
        validate_credentials("net", &"\u{e9}".repeat(8)),
        Err(CredentialError::InvalidPassphrase)
    );
    // An SSID error wins over a passphrase error, through Rust and C alike.
    assert_eq!(
        validate_credentials("", "x"),
        Err(CredentialError::InvalidSsid)
    );
    assert_eq!(unsafe { oh_validate(null(), 0, null(), 0) }, 1);
}

#[test]
fn cross_password_bytes_are_accepted_only_below_31_after_masking() {
    for low in 0u8..=255 {
        let block = [low; 16];
        let expected = (low & 31) < 31;
        assert_eq!(
            password_from_random16(&block).is_some(),
            expected,
            "byte {low}"
        );
    }
    let all_thirty = password_from_random16(&[30; 16]).unwrap();
    assert_eq!(all_thirty, "9999-9999-9999-9999");
    for bad in [31u8, 63, 95, 127, 159, 191, 223, 255] {
        for position in [0, 7, 15] {
            let mut block = [30u8; 16];
            block[position] = bad;
            assert_eq!(password_from_random16(&block), None, "{bad} at {position}");
            let mut out = [0x5a; 24];
            let code = unsafe { oh_generate_password(block.as_ptr(), 16, out.as_mut_ptr(), 24) };
            assert_eq!(code, RETRY);
            assert_eq!(out, [0x5a; 24], "nothing written on retry");
        }
    }
    // The masked value, not the raw byte, picks the character, and every password is
    // a valid passphrase.
    let mixed: [u8; 16] = std::array::from_fn(|i| ((i % 8) as u8) * 32 + (i as u8));
    let password = password_from_random16(&mixed).unwrap();
    assert_eq!(password.len(), 19);
    assert!(validate_credentials("net", &password).is_ok());
    assert!(!password.contains(['0', '1', 'i', 'l', 'o']));
}

#[test]
fn cross_display_names_count_utf16_and_drop_invisible_text() {
    let emoji = "\u{1f600}";
    // A 2-unit character that would end at unit 65 is dropped whole, never split.
    assert_eq!(
        sanitize_display_name(&format!("{}{emoji}", "a".repeat(63))),
        "a".repeat(63)
    );
    assert_eq!(
        sanitize_display_name(&format!("{}{emoji}", "a".repeat(62))),
        format!("{}{emoji}", "a".repeat(62))
    );
    // Thirty-two emoji are exactly 64 units; a thirty-third is cut.
    assert_eq!(sanitize_display_name(&emoji.repeat(33)), emoji.repeat(32));
    // 3-byte BMP characters count one unit each.
    assert_eq!(
        sanitize_display_name(&"\u{65e5}".repeat(70)),
        "\u{65e5}".repeat(64)
    );
    for hidden in [
        '\u{200b}', '\u{200c}', '\u{200d}', '\u{2060}', '\u{202e}', '\u{2066}', '\u{feff}',
        '\u{1b}', '\u{7f}',
    ] {
        let raw = format!("{hidden}Ph{hidden}one{hidden}");
        assert_eq!(
            sanitize_display_name(&raw),
            "Phone",
            "U+{:04X}",
            hidden as u32
        );
    }
    // .NET Framework 4.8 files U+00AD under DashPunctuation, not Format, so the host
    // keeps a soft hyphen; the shared core must agree rather than follow newer Unicode.
    assert_eq!(sanitize_display_name("a\u{ad}b"), "a\u{ad}b");
    // Hidden characters never count toward the limit.
    let padded = format!("{}{}", "\u{200b}".repeat(100), "b".repeat(64));
    assert_eq!(sanitize_display_name(&padded), "b".repeat(64));
    assert_eq!(sanitize_display_name(" \t\u{3000} "), "");
    assert_eq!(sanitize_display_name("a \u{3000}\u{2003} b"), "a b");
    // Output is always valid for a C# string of at most 64 UTF-16 units.
    for raw in [emoji.repeat(40), format!("x{}", emoji.repeat(40))] {
        assert!(sanitize_display_name(&raw).encode_utf16().count() <= 64);
    }
}

#[test]
fn cross_redaction_prefers_the_longest_overlapping_secret() {
    assert_eq!(
        redact_support_text(
            "key=hunter2hunter22",
            &["hunter2", "hunter22", "hunter2hunter22"]
        ),
        "key=[password]"
    );
    // The passphrase goes first, so a network name inside it can't leave a fragment.
    assert_eq!(
        redact_support_text_with_names(
            "join CafeNet with CafeNet-pass",
            &["CafeNet"],
            "CafeNet-pass"
        ),
        "join [network name] with [password]"
    );
    assert_eq!(
        redact_support_text_with_names("Home-5G then Home", &["Home", "Home-5G"], ""),
        "[network name] then [network name]"
    );
    // Symbol edges match anywhere; letter edges need a word boundary.
    assert_eq!(
        redact_support_text_with_names("x#!net!#y net network", &["#!net!#", "net"], ""),
        "x[network name]y [network name] network"
    );
    // Duplicates and empty names change nothing.
    assert_eq!(
        redact_support_text_with_names("plain", &["", "", "plain", "plain"], ""),
        "[network name]"
    );
}

#[test]
fn cross_mac_and_ip_redaction_resists_times_versions_and_ids() {
    for (text, expected) in [
        ("mac 00:1A:2b:3C:4d:5E end", "mac [MAC address] end"),
        ("mac 00-1A-2B-3C-4D-5E end", "mac [MAC address] end"),
        ("mac 001a2b3c4d5e end", "mac [MAC address] end"),
        ("at 2026-12-13T14:21:43Z", "at 2026-12-13T14:21:43Z"),
        ("took 12:34:56.789", "took 12:34:56.789"),
        ("build 10.0.19041.1", "build 10.0.19041.1"),
        ("version 192.168.0.1", "version 192.168.0.1"),
        ("id 001a2b3c4d5e6f", "id 001a2b3c4d5e6f"),
        ("x001a2b3c4d5e", "x001a2b3c4d5e"),
        ("gw 10.42.0.1/24", "gw [IPv4 address]/24"),
        ("dns 2001:db8::53 ok", "dns [IPv6 address] ok"),
        ("ll fe80::a%wlan0 ok", "ll [IPv6 address] ok"),
        ("lo ::1.", "lo [IPv6 address]."),
        ("bad 999.1.1.1", "bad 999.1.1.1"),
    ] {
        assert_eq!(redact_support_text(text, &[]), expected, "{text}");
    }
    // Nothing that looks like an address survives in a mixed line.
    let line = "client aa:bb:cc:dd:ee:ff at 192.168.137.50 via fe80::1 at 09:15:00";
    let redacted = redact_support_text(line, &[]);
    assert!(
        !redacted.contains("aa:bb") && !redacted.contains("192.168") && !redacted.contains("fe80")
    );
    assert!(redacted.ends_with("09:15:00"));
}
