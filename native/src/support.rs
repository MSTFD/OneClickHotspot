//! Display names and support bundle redaction, matching the .NET Framework host.
mod categories;
use categories::{DIGIT, FORMAT, LETTER, WORD_EXTRA};
use std::cmp::Reverse;

fn in_category(c: char, boundaries: &[u32]) -> bool {
    boundaries.partition_point(|&start| start <= c as u32) % 2 == 1
}

/// Strip controls and formatting before collapsing spaces. Count UTF-16 units
/// so that the 64-unit cutoff and treatment of supplementary characters agree
/// with ClientSanitizer.SanitizeDisplayName.
pub fn sanitize_display_name(raw: &str) -> String {
    let mut result = String::with_capacity(raw.len().min(64));
    let mut units = 0;
    let mut space = false;
    for c in raw.chars() {
        if c.is_control() || matches!(c, '\u{2028}' | '\u{2029}') || in_category(c, FORMAT) {
            continue;
        }
        if c.is_whitespace() {
            space = units != 0;
            continue;
        }
        units += usize::from(space) + c.len_utf16();
        if units > 64 {
            break;
        }
        if space {
            result.push(' ');
            space = false;
        }
        result.push(c);
        if units == 64 {
            break;
        }
    }
    result
}

fn digit(c: char) -> bool {
    c.is_ascii_digit() || (!c.is_ascii() && in_category(c, DIGIT))
}

fn name_edge(c: char) -> bool {
    c == '_' || c.is_ascii_alphanumeric() || (!c.is_ascii() && (in_category(c, LETTER) || digit(c)))
}

fn word(c: char) -> bool {
    name_edge(c) || (!c.is_ascii() && in_category(c, WORD_EXTRA))
}

// .NET's \b additionally treats the two joiners as word characters.
fn boundary_word(c: char) -> bool {
    matches!(c, '\u{200c}' | '\u{200d}') || word(c)
}

// Test each possible start, advancing by a whole match only on success. This
// also handles overlapping literals where the first one's word edge failed.
fn replace_matches(
    text: String,
    replacement: &str,
    length_at: impl Fn(&str, &str) -> Option<usize>,
) -> String {
    let mut result = String::new();
    let mut copied = 0;
    for (i, _) in text.char_indices() {
        if i >= copied
            && let Some(len) = length_at(&text[..i], &text[i..])
        {
            result.push_str(&text[copied..i]);
            result.push_str(replacement);
            copied = i + len;
        }
    }
    if copied == 0 {
        return text;
    }
    result.push_str(&text[copied..]);
    result
}

fn longest_first<'a>(values: &[&'a str]) -> Vec<&'a str> {
    let mut seen = std::collections::HashSet::new();
    let mut sorted: Vec<_> = values
        .iter()
        .copied()
        .filter(|s| !s.is_empty() && seen.insert(*s))
        .collect();
    sorted.sort_by_cached_key(|s| Reverse(s.encode_utf16().count()));
    sorted
}

/// Treat every untyped secret as a password: exact, case-sensitive, even inside
/// words. For the host's separate network-name rules use redact_support_text_with_names.
pub fn redact_support_text(text: &str, secrets: &[&str]) -> String {
    let mut text = text.to_owned();
    for secret in longest_first(secrets) {
        text = text.replace(secret, "[password]");
    }
    redact_addresses(text)
}

/// Like Support.Redact, replace the literal password first, then distinct names
/// longest first, testing word boundaries only at letter, digit or '_' edges.
pub fn redact_support_text_with_names(text: &str, names: &[&str], passphrase: &str) -> String {
    let mut text = if passphrase.is_empty() {
        text.to_owned()
    } else {
        text.replace(passphrase, "[password]")
    };
    for name in longest_first(names) {
        if !text.contains(name) {
            continue;
        }
        let left = name.chars().next().is_some_and(name_edge);
        let right = name.chars().next_back().is_some_and(name_edge);
        text = replace_matches(text, "[network name]", |before, rest| {
            let after = rest.strip_prefix(name)?;
            if left && before.chars().next_back().is_some_and(word)
                || right && after.chars().next().is_some_and(word)
            {
                return None;
            }
            Some(name.len())
        });
    }
    redact_addresses(text)
}

fn redact_addresses(text: String) -> String {
    let text = replace_matches(text, "[MAC address]", mac_length);
    let text = replace_matches(text, "[IPv4 address]", ipv4_length);
    replace_matches(text, "[IPv6 address]", ipv6_length)
}

fn mac_length(before: &str, rest: &str) -> Option<usize> {
    if !rest.as_bytes().first()?.is_ascii_hexdigit()
        || before.chars().next_back().is_some_and(boundary_word)
    {
        return None;
    }
    // The two-digit form accepts mixed separators. A bare suffix of a GUID stays.
    let (len, group, separators): (_, _, &[u8]) = match rest.as_bytes().get(2)? {
        b':' | b'-' => (17, 2, b":-"),
        _ if rest.as_bytes().get(4) == Some(&b'.') => (14, 4, b"."),
        _ if !before.ends_with('-') => (12, 12, b""),
        _ => return None,
    };
    let candidate = rest.get(..len)?;
    if rest[len..].chars().next().is_some_and(boundary_word) {
        return None;
    }
    candidate
        .bytes()
        .enumerate()
        .all(|(i, b)| {
            if i % (group + 1) == group {
                separators.contains(&b)
            } else {
                b.is_ascii_hexdigit()
            }
        })
        .then_some(len)
}

fn ipv4_length(before: &str, rest: &str) -> Option<usize> {
    if !digit(rest.chars().next()?)
        || before.ends_with("version ")
        || before.chars().next_back().is_some_and(boundary_word)
    {
        return None;
    }
    let mut tail = rest;
    for part in 0..4 {
        if part != 0 {
            tail = tail.strip_prefix('.')?;
        }
        let mut chars = tail.chars();
        let first = chars.next().filter(|&c| digit(c))?;
        if let Some(second) = chars.clone().next().filter(|&c| digit(c)) {
            chars.next();
            if let Some(third) = chars.clone().next().filter(|&c| digit(c)) {
                // Mirrors 25[0-5]|2[0-4]\d|1?\d?\d, including Unicode decimal digits.
                if !matches!(
                    (first, second, third),
                    ('1', _, _) | ('2', '0'..='4', _) | ('2', '5', '0'..='5')
                ) {
                    return None;
                }
                chars.next();
            }
        }
        tail = chars.as_str();
    }
    (!tail.chars().next().is_some_and(boundary_word)).then_some(rest.len() - tail.len())
}

fn ipv6_length(before: &str, rest: &str) -> Option<usize> {
    let blocked = |c| c == ':' || word(c);
    if !matches!(rest.as_bytes().first()?, b':' | b'0'..=b'9' | b'a'..=b'f' | b'A'..=b'F')
        || before.chars().next_back().is_some_and(blocked)
    {
        return None;
    }
    // Support.Redact deliberately accepts address-like fragments, but keeps times.
    let mut colons = 0;
    let mut digits = 0;
    let mut len = 0;
    for b in rest.bytes() {
        if b == b':' {
            colons += 1;
            digits = 0;
        } else if b.is_ascii_hexdigit() {
            digits += 1;
        } else {
            break;
        }
        if colons > 7 || digits > 4 {
            return None;
        }
        len += 1;
    }
    if (colons < 3 && !rest[..len].contains("::"))
        || rest[len..].chars().next().is_some_and(blocked)
    {
        return None;
    }
    if let Some(scope) = rest[len..].strip_prefix('%') {
        let size: usize = scope
            .chars()
            .take_while(|&c| word(c))
            .map(char::len_utf8)
            .sum();
        if size != 0 && !scope[size..].starts_with(':') {
            len += size + 1;
        }
    }
    Some(len)
}
