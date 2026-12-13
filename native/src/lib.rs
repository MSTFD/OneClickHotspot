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
    4
}

fn is_disallowed_ssid_char(c: char) -> bool {
    c.is_control()
        || matches!(
            c,
            '\u{061C}'
                | '\u{200E}'
                | '\u{200F}'
                | '\u{2028}'
                | '\u{2029}'
                | '\u{202A}'..='\u{202E}'
                | '\u{2066}'..='\u{2069}'
                | '\u{FEFF}'
        )
}

fn is_valid_ssid(ssid: &str) -> bool {
    !ssid.is_empty()
        && ssid.len() <= 32
        && !ssid.trim().is_empty()
        && !ssid.chars().any(is_disallowed_ssid_char)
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
        let Ok(ssid) = std::str::from_utf8(ssid) else {
            return 1;
        };
        if !is_valid_ssid(ssid) {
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

fn scrub(bytes: &mut [u8]) {
    for byte in bytes {
        unsafe { std::ptr::write_volatile(byte, 0) };
    }
    std::sync::atomic::compiler_fence(Ordering::SeqCst);
}

struct SecretBytes(Vec<u8>);

impl Drop for SecretBytes {
    fn drop(&mut self) {
        scrub(&mut self.0);
    }
}

fn push_escaped_wifi(value: &str, output: &mut Vec<u8>) {
    for c in value.chars() {
        if matches!(c, '\\' | ';' | ',' | ':' | '"') {
            output.push(b'\\');
        }
        let mut buf = [0u8; 4];
        output.extend_from_slice(c.encode_utf8(&mut buf).as_bytes());
    }
}

fn build_wifi_payload(ssid: &str, pass: &str, sae: bool) -> SecretBytes {
    // A WPA3-only network is SAE; WPA covers WPA2 and WPA3 transition mode.
    let prefix: &[u8] = if sae {
        b"WIFI:T:SAE;S:"
    } else {
        b"WIFI:T:WPA;S:"
    };
    let mut payload = SecretBytes(Vec::with_capacity(
        prefix.len() + ssid.len() * 2 + 3 + pass.len() * 2 + 2,
    ));
    payload.0.extend_from_slice(prefix);
    push_escaped_wifi(ssid, &mut payload.0);
    payload.0.extend_from_slice(b";P:");
    push_escaped_wifi(pass, &mut payload.0);
    payload.0.extend_from_slice(b";;");
    payload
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
        let payload = build_wifi_payload(ssid, pass, sae != 0);
        if output.is_null() || capacity < payload.0.len() as u32 {
            return -122;
        }
        unsafe {
            std::ptr::copy_nonoverlapping(payload.0.as_ptr(), output, payload.0.len());
        }
        payload.0.len() as i32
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

// The caller supplies writable storage disjoint from the payload.
unsafe fn render_qr_bytes(payload: &[u8], pixels: u32, output: *mut u8, capacity: u32) -> i32 {
    if payload.len() > 1024 || pixels == 0 || pixels > 4096 || output.is_null() {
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
    // Initialize before forming &mut [u8] so uninitialized caller buffers are strictly valid.
    unsafe { std::ptr::write_bytes(output, 255, length) };
    let data = unsafe { slice::from_raw_parts_mut(output, length) };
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
        unsafe { render_qr_bytes(payload, pixels, output, capacity) }
    })
}

/// # Safety
/// Inputs must be readable for their byte lengths. Output must be writable for
/// `capacity` bytes and must not overlap either input.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_wifi_qr_render(
    ssid: *const u8,
    ssid_len: u32,
    pass: *const u8,
    pass_len: u32,
    sae: u32,
    pixels: u32,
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
        let payload = build_wifi_payload(ssid, pass, sae != 0);
        unsafe { render_qr_bytes(&payload.0, pixels, output, capacity) }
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
    Ok(overlaps_gateway(address, prefix, gateway))
}

fn overlaps_gateway(address: Ipv4Addr, prefix: u32, gateway: Ipv4Addr) -> bool {
    let bits = prefix.min(24);
    let mask = if bits == 0 {
        0
    } else {
        u32::MAX << (32 - bits)
    };
    u32::from(address) & mask == u32::from(gateway) & mask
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
        if flags.is_null() || !flags.is_aligned() || count > 4096 {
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
    if !(2_400_000..=7_200_000).contains(&kilohertz) {
        0
    } else if kilohertz < 3_000_000 {
        24
    } else if kilohertz < 5_925_000 {
        5
    } else {
        6
    }
}

fn skip_dns_name(packet: &[u8], start: usize) -> Option<usize> {
    let mut cur = start;
    let mut end = None;
    let mut expanded = 1; // Include the root label.
    for _ in 0..128 {
        let b = *packet.get(cur)?;
        if b == 0 {
            return Some(end.unwrap_or(cur + 1));
        }
        if b & 0xc0 == 0xc0 {
            let b2 = *packet.get(cur + 1)?;
            let target = (((b & 0x3f) as usize) << 8) | (b2 as usize);
            if target < 12 || target >= cur {
                return None;
            }
            if end.is_none() {
                end = Some(cur + 2);
            }
            cur = target;
        } else if b & 0xc0 != 0 {
            return None;
        } else {
            expanded += 1 + b as usize;
            if expanded > 255 {
                return None;
            }
            let next = cur.checked_add(1 + b as usize)?;
            if next >= packet.len() {
                return None;
            }
            cur = next;
        }
    }
    None
}

fn dns_reply_status(reply: &[u8], query: &[u8]) -> i32 {
    if !(query.len() >= 17
        && reply.len() >= query.len()
        && reply[..2] == query[..2]
        && reply[2] & 0xfa == 0x80
        && reply[3] & 0x40 == 0
        && reply[4..6] == [0, 1]
        && skip_dns_name(query, 12) == Some(query.len() - 4)
        && reply[12..query.len() - 4].eq_ignore_ascii_case(&query[12..query.len() - 4])
        && reply[query.len() - 4..query.len()] == query[query.len() - 4..])
    {
        return 0;
    }
    let count = |i: usize| u16::from_be_bytes([reply[i], reply[i + 1]]) as usize;
    let answers = count(6);
    let mut pos = query.len();
    let mut has_a = false;
    // Validate all declared sections, including negative replies with an SOA.
    for i in 0..answers + count(8) + count(10) {
        let Some(next) = skip_dns_name(reply, pos) else {
            return 0;
        };
        pos = next;
        let Some(rdata_start) = pos.checked_add(10) else {
            return 0;
        };
        if rdata_start > reply.len() {
            return 0;
        }
        let rtype = u16::from_be_bytes([reply[pos], reply[pos + 1]]);
        let rclass = u16::from_be_bytes([reply[pos + 2], reply[pos + 3]]);
        let rdlen = u16::from_be_bytes([reply[pos + 8], reply[pos + 9]]) as usize;
        let Some(rdata_end) = rdata_start.checked_add(rdlen) else {
            return 0;
        };
        if rdata_end > reply.len() {
            return 0;
        }
        if rtype == 1 && rclass == 1 {
            if rdlen != 4 {
                return 0;
            }
            if i < answers && reply[rdata_start..rdata_end] != [0; 4] {
                has_a = true;
            }
        } else if rtype == 5 && rclass == 1 && skip_dns_name(reply, rdata_start) != Some(rdata_end)
        {
            return 0;
        }
        pos = rdata_end;
    }
    // A valid reply without a usable A record (including CNAME-only) reached us.
    if reply[3] & 15 != 0 || !has_a { 2 } else { 1 }
}

fn dns_with_fallback(mut probe: impl FnMut(&str) -> i32) -> i32 {
    match probe("www.msftconnecttest.com") {
        // Even if the second query times out, the first reply proved UDP reachability.
        2 => {
            if probe("example.com") == 1 {
                1
            } else {
                2
            }
        }
        status => status,
    }
}

fn dns_probe(gateway: &str, timeout_ms: u32) -> i32 {
    static NEXT_ID: AtomicU16 = AtomicU16::new(0x4a71);
    let Ok(gateway) = gateway.parse::<Ipv4Addr>() else {
        return 0;
    };
    let Ok(socket) = UdpSocket::bind((Ipv4Addr::UNSPECIFIED, 0)) else {
        return 0;
    };
    let timeout = Some(Duration::from_millis(timeout_ms.clamp(1, 2000) as u64));
    if socket.set_read_timeout(timeout).is_err()
        || socket.set_write_timeout(timeout).is_err()
        || socket.connect(SocketAddrV4::new(gateway, 53)).is_err()
    {
        return 0;
    }
    dns_with_fallback(|host| {
        let mut query = [0u8; 64];
        query[..2].copy_from_slice(&NEXT_ID.fetch_add(1, Ordering::Relaxed).to_be_bytes());
        query[2] = 1; // Recursion desired.
        query[5] = 1; // One question.
        let mut pos = 12;
        for label in host.split('.') {
            query[pos] = label.len() as u8;
            pos += 1;
            query[pos..pos + label.len()].copy_from_slice(label.as_bytes());
            pos += label.len();
        }
        query[pos..pos + 5].copy_from_slice(&[0, 0, 1, 0, 1]);
        let query = &query[..pos + 5];
        if socket.send(query).is_err() {
            return 0;
        }
        let mut response = [0; 4096];
        match socket.recv(&mut response) {
            Ok(len) => dns_reply_status(&response[..len], query),
            Err(_) => 0,
        }
    })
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
        dns_probe(gateway, timeout_ms)
    })
}
