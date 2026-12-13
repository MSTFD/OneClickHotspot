#ifndef HOTSPOT_CORE_H
#define HOTSPOT_CORE_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/*
 * ABI 4, C calling convention. All memory is caller-owned for the duration
 * of each call. Inputs are readable byte spans (NULL allowed at length zero).
 * Supply a non-NULL writable output of capacity bytes disjoint from the inputs.
 * Lengths and capacities count bytes, without a trailing NUL. No terminator
 * is written. Erase caller-owned randomness, credentials and QR data after use.
 *
 * Errors: -87 invalid argument, -122 insufficient output space, -31 internal
 * failure. No partial output on invalid arguments or insufficient space.
 * Text is UTF-8 except where a narrower character set is specified below.
 */
uint32_t oh_abi_version(void);

/* 0 valid, 1 invalid SSID (1..32 UTF-8 bytes), 2 invalid passphrase
 * (8..63 printable ASCII bytes). SSID errors take precedence. */
int32_t oh_validate(const uint8_t *ssid, uint32_t ssid_len,
                    const uint8_t *pass, uint32_t pass_len);

/* Wi-Fi encoders take up to 1024 bytes per field. Validate separately.
 * sae == 0 selects WPA, any other value selects SAE. Returns the escaped
 * payload length written, or -122 for a NULL or undersized output. */
int32_t oh_wifi_payload(const uint8_t *ssid, uint32_t ssid_len,
                        const uint8_t *pass, uint32_t pass_len, uint32_t sae,
                        uint8_t *output, uint32_t capacity);

/* Renderers return side in pixels. Output is side*side*4 packed opaque BGRA
 * bytes in row order, including a four-module white border. pixels (1..4096)
 * is rounded down to a whole module scale, minimum one pixel per module.
 * For tiny requests side can exceed pixels. 4*max(pixels,61)^2 bytes suffice.
 * QR versions 1..9, level L. Payloads that do not fit return -87.
 * oh_qr_render accepts up to 1024 arbitrary bytes. */
int32_t oh_qr_render(const uint8_t *payload, uint32_t len, uint32_t pixels,
                     uint8_t *output, uint32_t capacity);
int32_t oh_wifi_qr_render(const uint8_t *ssid, uint32_t ssid_len,
                          const uint8_t *pass, uint32_t pass_len, uint32_t sae,
                          uint32_t pixels, uint8_t *output, uint32_t capacity);

/* IPv4 CIDR versus gateway's /24. Each input <= 64 bytes.
 * Returns 1 for overlap, 0 for disjoint, -87 for invalid inputs. */
int32_t oh_overlaps(const uint8_t *cidr, uint32_t len,
                    const uint8_t *gateway, uint32_t gateway_len);

/* count is the number of aligned uint32_t elements (0..4096).
 * Flags: 1 online (required), 2 physical, 4 system default, 8 user choice.
 * Returns a zero-based index or -1 for none. User choice outranks physical,
 * then default. The first tied entry wins. */
int32_t oh_pick_source(const uint32_t *flags, uint32_t count);

/* Returns 24 for 2.4 GHz, 5 for 5 GHz, 6 for 6 GHz, 0 for unknown. */
int32_t oh_band_of(uint32_t kilohertz);

/* Blocking IPv4 DNS probe, gateway <= 64 bytes. Timeout clamped to 1..2000
 * ms per socket operation. A negative reply may trigger a second query.
 * Returns 0 for no reply or invalid IPv4, 1 for a usable A record,
 * 2 for a reply without a usable A record (including refusal). */
int32_t oh_dns_probe(const uint8_t *gateway, uint32_t len, uint32_t timeout_ms);

/* Supply exactly 16 OS CSPRNG bytes. Returns 19 for xxxx-xxxx-xxxx-xxxx,
 * -87 for NULL pointers or wrong length, -122 for capacity < 19, or -2
 * for rejection sampling. On -2 retry with 16 entirely fresh random bytes. */
int32_t oh_generate_password(const uint8_t *random16, uint32_t len,
                             uint8_t *output, uint32_t capacity);

/* Remove controls and format characters, normalize spaces, limit to 64 UTF-16
 * units. Returns UTF-8 bytes written (possibly 0). 192 bytes always suffice.
 * Returns -87 for invalid UTF-8, len > INT32_MAX or NULL output. */
int32_t oh_sanitize_name(const uint8_t *raw, uint32_t len,
                         uint8_t *output, uint32_t capacity);

/* Support redaction is Rust-only (redact_support_text and
 * redact_support_text_with_names). ABI 4 has no oh_redact_text export. */

#ifdef __cplusplus
}
#endif
#endif
