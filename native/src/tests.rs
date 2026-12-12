use super::*;
use std::ptr::{null, null_mut};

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
        assert_eq!(
            unsafe { oh_pick_source(flags.as_ptr(), flags.len() as u32) },
            expected
        );
    }
}

#[test]
fn subnet_validation_and_boundaries() {
    assert_eq!(overlaps("192.168.136.10/23", "192.168.137.1"), Ok(true));
    assert_eq!(overlaps("192.168.136.10/24", "192.168.137.1"), Ok(false));
    assert_eq!(overlaps("192.168.137.1/24", "192.168.137.1"), Ok(true));
    assert_eq!(overlaps("1.2.3.4/0", "192.168.137.1"), Ok(true));
    for invalid in [
        "x/24",
        "192.168.0.1/-1",
        "192.168.0.1/33",
        "1.2.3.4",
        "::1/24",
    ] {
        assert!(overlaps(invalid, "192.168.137.1").is_err());
    }
}

#[test]
fn dns_health_requires_a_matching_successful_nontruncated_answer() {
    let query = [7, 9, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, b'a', 0, 0, 1, 0, 1];
    let mut reply = query.to_vec();
    reply[2] = 0x81;
    reply[7] = 1;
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

#[test]
fn wifi_adapters_are_judged_by_their_driver_and_working_ones_come_first() {
    use crate::windows::{is_wifi, rank};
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
    assert!(rank(0, false) > rank(22, true));
    assert!(rank(0, true) > rank(0, false));
    assert!(rank(10, true) > rank(22, false));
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
    }

    let mut sensitive = b"super-secret-passphrase".to_vec();
    scrub(&mut sensitive);
    assert!(sensitive.iter().all(|b| *b == 0));
}
