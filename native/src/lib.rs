//! Native processing for the portable WinForms host. Buffers stay caller-owned.
//! Every export validates lengths and catches panics before returning through C ABI.
#[cfg(test)]
mod tests;
mod windows;

use qrcodegen::{QrCode, QrCodeEcc, QrSegment, Version};
use std::net::{Ipv4Addr, SocketAddrV4, UdpSocket};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::slice;
use std::sync::atomic::{AtomicU16, Ordering};
use std::time::Duration;

const INVALID: i32 = -87;
const FAILED: i32 = -31;

fn guarded(action: impl FnOnce() -> i32) -> i32 {
    catch_unwind(AssertUnwindSafe(action)).unwrap_or(FAILED)
}

// The host owns valid buffers of the supplied lengths for the duration of each call.
unsafe fn input<'a>(data: *const u8, len: u32, limit: u32) -> Result<&'a [u8], i32> {
    if len > limit || (len != 0 && data.is_null()) {
        return Err(INVALID);
    }
    if len == 0 {
        Ok(&[])
    } else {
        Ok(unsafe { slice::from_raw_parts(data, len as usize) })
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn oh_abi_version() -> u32 {
    2
}

/// # Safety
/// Non-null input pointers must be readable for their stated byte lengths during the call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_validate(
    ssid: *const u8,
    ssid_len: u32,
    pass: *const u8,
    pass_len: u32,
) -> i32 {
    guarded(|| {
        if ssid_len == 0 || ssid_len > 32 {
            return 1;
        }
        let Ok(ssid) = (unsafe { input(ssid, ssid_len, 32) }) else {
            return INVALID;
        };
        if ssid.is_empty() || ssid.len() > 32 || std::str::from_utf8(ssid).is_err() {
            return 1;
        }
        if !(8..=63).contains(&pass_len) {
            return 2;
        }
        let Ok(pass) = (unsafe { input(pass, pass_len, 63) }) else {
            return INVALID;
        };
        if !(8..=63).contains(&pass.len()) || !pass.iter().all(|c| (32..=126).contains(c)) {
            return 2;
        }
        0
    })
}

fn escape_wifi(value: &str, output: &mut String) {
    for c in value.chars() {
        if matches!(c, '\\' | ';' | ',' | ':' | '"') {
            output.push('\\');
        }
        output.push(c);
    }
}

/// # Safety
/// Inputs must be readable for their byte lengths. Output must be writable for
/// `capacity` bytes and must not overlap either input.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_wifi_payload(
    ssid: *const u8,
    ssid_len: u32,
    pass: *const u8,
    pass_len: u32,
    sae: u32,
    output: *mut u8,
    capacity: u32,
) -> i32 {
    guarded(|| {
        let (Ok(ssid), Ok(pass)) = (unsafe { input(ssid, ssid_len, 1024) }, unsafe {
            input(pass, pass_len, 1024)
        }) else {
            return INVALID;
        };
        let (Ok(ssid), Ok(pass)) = (std::str::from_utf8(ssid), std::str::from_utf8(pass)) else {
            return INVALID;
        };
        // A WPA3-only network is SAE; WPA covers WPA2 and WPA3 transition mode.
        let mut payload = String::from(if sae != 0 {
            "WIFI:T:SAE;S:"
        } else {
            "WIFI:T:WPA;S:"
        });
        escape_wifi(ssid, &mut payload);
        payload.push_str(";P:");
        escape_wifi(pass, &mut payload);
        payload.push_str(";;");
        if output.is_null() || capacity < payload.len() as u32 {
            return -122;
        }
        unsafe {
            std::ptr::copy_nonoverlapping(payload.as_ptr(), output, payload.len());
        }
        payload.len() as i32
    })
}

fn qr(payload: &[u8]) -> Result<QrCode, i32> {
    let mut segments = Vec::with_capacity(2);
    if !payload.is_ascii() {
        segments.push(QrSegment::make_eci(26));
    }
    segments.push(QrSegment::make_bytes(payload));
    QrCode::encode_segments_advanced(
        &segments,
        QrCodeEcc::Low,
        Version::new(1),
        Version::new(9),
        None,
        false,
    )
    .map_err(|_| INVALID)
}

/// # Safety
/// Payload must be readable for `len` bytes. Output must be writable for
/// `capacity` bytes and must not overlap the payload.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_qr_render(
    payload: *const u8,
    len: u32,
    pixels: u32,
    output: *mut u8,
    capacity: u32,
) -> i32 {
    guarded(|| {
        let Ok(payload) = (unsafe { input(payload, len, 1024) }) else {
            return INVALID;
        };
        if pixels == 0 || pixels > 4096 || output.is_null() {
            return INVALID;
        }
        let Ok(code) = qr(payload) else {
            return INVALID;
        };
        let modules = code.size() as usize + 8;
        let scale = (pixels as usize / modules).max(1);
        let side = modules * scale;
        let length = side * side * 4;
        if (capacity as usize) < length {
            return -122;
        }
        let data = unsafe { slice::from_raw_parts_mut(output, length) };
        data.fill(255);
        // BGRA, integer-sized modules and a four-module quiet zone; no interpolation.
        for y in 0..code.size() {
            for x in 0..code.size() {
                if code.get_module(x, y) {
                    for dy in 0..scale {
                        let offset =
                            (((y as usize + 4) * scale + dy) * side + (x as usize + 4) * scale) * 4;
                        for pixel in data[offset..offset + scale * 4].as_chunks_mut::<4>().0 {
                            pixel[..3].fill(0);
                        }
                    }
                }
            }
        }
        side as i32
    })
}

fn overlaps(cidr: &str, gateway: &str) -> Result<bool, ()> {
    let (address, prefix) = cidr.split_once('/').ok_or(())?;
    let address: Ipv4Addr = address.parse().map_err(|_| ())?;
    let gateway: Ipv4Addr = gateway.parse().map_err(|_| ())?;
    let prefix: u32 = prefix.parse().map_err(|_| ())?;
    if prefix > 32 {
        return Err(());
    }
    let bits = prefix.min(24);
    let mask = if bits == 0 {
        0
    } else {
        u32::MAX << (32 - bits)
    };
    Ok(u32::from(address) & mask == u32::from(gateway) & mask)
}

/// # Safety
/// Both input pointers must be readable for their stated byte lengths during the call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_overlaps(
    cidr: *const u8,
    len: u32,
    gateway: *const u8,
    gateway_len: u32,
) -> i32 {
    guarded(|| {
        let (Ok(cidr), Ok(gateway)) = (unsafe { input(cidr, len, 64) }, unsafe {
            input(gateway, gateway_len, 64)
        }) else {
            return INVALID;
        };
        let (Ok(cidr), Ok(gateway)) = (std::str::from_utf8(cidr), std::str::from_utf8(gateway))
        else {
            return INVALID;
        };
        overlaps(cidr, gateway).map(|v| v as i32).unwrap_or(INVALID)
    })
}

/// # Safety
/// A non-null `flags` must point to `count` readable, aligned u32 values.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_pick_source(flags: *const u32, count: u32) -> i32 {
    guarded(|| {
        if count == 0 {
            return -1;
        }
        if flags.is_null() || count > 4096 {
            return INVALID;
        }
        let flags = unsafe { slice::from_raw_parts(flags, count as usize) };
        let mut best = -1;
        let mut best_score = 0;
        for (i, flags) in flags.iter().enumerate() {
            // Online, physical, Windows' default, user's choice.
            if flags & 1 == 0 {
                continue;
            }
            let score = 1 + (flags & 2) * 2 + (flags & 4) / 4 + (flags & 8) * 2;
            if score > best_score {
                best = i as i32;
                best_score = score;
            }
        }
        best
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn oh_band_of(kilohertz: u32) -> i32 {
    if kilohertz < 3_000_000 {
        24
    } else if kilohertz < 5_925_000 {
        5
    } else {
        6
    }
}

fn dns_reply_matches(reply: &[u8], query: &[u8]) -> bool {
    reply.len() >= query.len()
        && reply[..2] == query[..2]
        && reply[2] & 0xfa == 0x80
        && reply[3] & 15 == 0
        && reply[4..6] == [0, 1]
        && reply[6..8] != [0, 0]
        && reply[12..query.len()] == query[12..]
}

fn dns_probe(gateway: &str, timeout_ms: u32) -> bool {
    static NEXT_ID: AtomicU16 = AtomicU16::new(0x4a71);
    let Ok(gateway) = gateway.parse::<Ipv4Addr>() else {
        return false;
    };
    let Ok(socket) = UdpSocket::bind((Ipv4Addr::UNSPECIFIED, 0)) else {
        return false;
    };
    let timeout = Some(Duration::from_millis(timeout_ms.clamp(1, 2000) as u64));
    if socket.set_read_timeout(timeout).is_err()
        || socket.set_write_timeout(timeout).is_err()
        || socket.connect(SocketAddrV4::new(gateway, 53)).is_err()
    {
        return false;
    }
    let id = NEXT_ID.fetch_add(1, Ordering::Relaxed).to_be_bytes();
    let mut query = vec![id[0], id[1], 1, 0, 0, 1, 0, 0, 0, 0, 0, 0];
    for label in "www.msftconnecttest.com".split('.') {
        query.push(label.len() as u8);
        query.extend_from_slice(label.as_bytes());
    }
    query.extend_from_slice(&[0, 0, 1, 0, 1]);
    if socket.send(&query).is_err() {
        return false;
    }
    let mut response = [0; 4096];
    match socket.recv(&mut response) {
        Ok(len) => dns_reply_matches(&response[..len], &query),
        Err(_) => false,
    }
}

/// # Safety
/// A non-null `gateway` must be readable for `len` bytes during the call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_dns_probe(gateway: *const u8, len: u32, timeout_ms: u32) -> i32 {
    guarded(|| {
        let Ok(gateway) = (unsafe { input(gateway, len, 64) }) else {
            return INVALID;
        };
        let Ok(gateway) = std::str::from_utf8(gateway) else {
            return INVALID;
        };
        dns_probe(gateway, timeout_ms) as i32
    })
}
