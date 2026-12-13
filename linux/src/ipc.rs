use crate::diagnose::Check;
use crate::platform::{Client, Network, Sensitive, Source, State, wipe};
use std::io;
use std::path::{Component, Path, PathBuf};

pub const CMD_ON: u8 = 1;
pub const CMD_OFF: u8 = 2;
pub const CMD_TOGGLE: u8 = 3;

pub const REPLY_OK: u8 = 0;
pub const REPLY_METERED: u8 = 4;
pub const REPLY_BUSY: u8 = 5;
pub const REPLY_FAILED: u8 = 6;

pub const SOCKET_NAME: &str = "oneclick-hotspot.sock";
pub const MAX_JSON_LINE: usize = 8192;

pub fn is_valid_binary_cmd(byte: u8) -> bool {
    matches!(byte, CMD_ON | CMD_OFF | CMD_TOGGLE)
}

/// Resolves the owner-only Unix socket path inside `$XDG_RUNTIME_DIR`.
/// Rejects relative paths or path traversal components (`..`).
pub fn socket_path_from_runtime_dir(runtime_dir: &str) -> io::Result<PathBuf> {
    if runtime_dir.is_empty() || runtime_dir.contains('\0') {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "XDG_RUNTIME_DIR is empty",
        ));
    }
    let path = Path::new(runtime_dir);
    if !path.is_absolute() || path.components().any(|c| matches!(c, Component::ParentDir)) {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "XDG_RUNTIME_DIR must be a clean absolute path",
        ));
    }
    Ok(path.join(SOCKET_NAME))
}

pub fn default_socket_path() -> io::Result<PathBuf> {
    let dir = std::env::var("XDG_RUNTIME_DIR")
        .map_err(|_| io::Error::new(io::ErrorKind::NotFound, "XDG_RUNTIME_DIR is not set"))?;
    socket_path_from_runtime_dir(&dir)
}

#[derive(Debug, PartialEq, Eq)]
pub enum IpcRequest {
    Binary(u8),
    Status,
    GetNetwork,
    On {
        allow_metered: bool,
    },
    Off,
    Toggle {
        allow_metered: bool,
    },
    Save {
        ssid: String,
        password: Sensitive,
        band: String,
        sae: bool,
        source: Option<String>,
    },
    SetOptions {
        auto_off: Option<u32>,
        notify_join: Option<bool>,
        startup: Option<bool>,
        source: Option<String>,
    },
    Diagnose,
    Fix {
        verbs: Vec<String>,
    },
    ExportBundle {
        path: String,
    },
}

/// Parses a single-line JSON IPC request from a mutable byte buffer and wipes
/// the raw buffer before returning (whether parsing succeeded or failed).
pub fn parse_json_request_and_wipe(raw: &mut [u8]) -> io::Result<IpcRequest> {
    let result = std::str::from_utf8(raw)
        .map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "Bad UTF-8"))
        .and_then(parse_json_request);
    wipe(raw);
    result
}

/// Parses a single-line JSON IPC request from the GTK4 GUI or CLI.
pub fn parse_json_request(line: &str) -> io::Result<IpcRequest> {
    let trimmed = line.trim();
    if trimmed.len() > MAX_JSON_LINE || !trimmed.starts_with('{') || !trimmed.ends_with('}') {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "Malformed JSON request",
        ));
    }
    let mut obj = parse_flat_json_object(trimmed)?;
    let cmd = obj
        .get_str("cmd")
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidData, "Missing cmd field"))?;

    match cmd {
        "status" => Ok(IpcRequest::Status),
        "get_network" => Ok(IpcRequest::GetNetwork),
        "on" => Ok(IpcRequest::On {
            allow_metered: obj.get_bool("allow_metered").unwrap_or(false),
        }),
        "off" => Ok(IpcRequest::Off),
        "toggle" => Ok(IpcRequest::Toggle {
            allow_metered: obj.get_bool("allow_metered").unwrap_or(false),
        }),
        "save" => {
            let ssid = obj
                .get_str("ssid")
                .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidData, "Missing ssid"))?
                .to_owned();
            let band = obj.get_str("band").unwrap_or("auto").to_owned();
            let sae = obj.get_bool("sae").unwrap_or(false);
            let source = obj.get_str("source").map(str::to_owned);
            let password = obj
                .take_secret("password")
                .or_else(|| obj.take_secret("passphrase"))
                .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidData, "Missing password"))?;
            Ok(IpcRequest::Save {
                ssid,
                password,
                band,
                sae,
                source,
            })
        }
        "set_options" => Ok(IpcRequest::SetOptions {
            auto_off: obj.get_u32("auto_off"),
            notify_join: obj.get_bool("notify_join"),
            startup: obj.get_bool("startup"),
            source: obj.get_str("source").map(str::to_owned),
        }),
        "diagnose" => Ok(IpcRequest::Diagnose),
        "fix" => {
            let verbs = obj.get_string_array("verbs").unwrap_or_default();
            Ok(IpcRequest::Fix { verbs })
        }
        "export_bundle" => {
            let path = obj
                .get_str("path")
                .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidData, "Missing path"))?
                .to_owned();
            Ok(IpcRequest::ExportBundle { path })
        }
        _ => Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "Unknown IPC command",
        )),
    }
}

pub fn json_escape(input: &str) -> String {
    let mut out = String::with_capacity(input.len() + 2);
    out.push('"');
    for c in input.chars() {
        match c {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if (c as u32) < 0x20 => {
                use std::fmt::Write;
                let _ = write!(out, "\\u{:04x}", c as u32);
            }
            c => out.push(c),
        }
    }
    out.push('"');
    out
}

#[derive(Clone, Debug)]
pub struct StatusPayload<'a> {
    pub state: State,
    pub clients: &'a [Client],
    pub max_clients: i32,
    pub sources: &'a [Source],
    pub chosen_source: Option<&'a str>,
    pub ssid: &'a str,
    pub band: &'a str,
    pub sae: bool,
    pub has_password: bool,
    pub auto_off_minutes: u32,
    pub auto_off_remaining_s: u64,
    pub notify_join: bool,
    pub startup: bool,
    pub message: &'a str,
}

/// Encodes full hotspot status (NEVER including the passphrase) as a single JSON line.
pub fn encode_status_json(p: &StatusPayload<'_>) -> String {
    let mut out = String::with_capacity(512);
    out.push_str("{\"ok\":true,\"state\":");
    out.push_str(&json_escape(p.state.name()));
    out.push_str(",\"client_count\":");
    out.push_str(&p.clients.len().to_string());
    out.push_str(",\"max_clients\":");
    out.push_str(&(if p.max_clients <= 0 { 8 } else { p.max_clients }).to_string());
    out.push_str(",\"ssid\":");
    out.push_str(&json_escape(p.ssid));
    out.push_str(",\"band\":");
    out.push_str(&json_escape(p.band));
    out.push_str(",\"sae\":");
    out.push_str(if p.sae { "true" } else { "false" });
    out.push_str(",\"has_password\":");
    out.push_str(if p.has_password { "true" } else { "false" });
    out.push_str(",\"chosen_source\":");
    out.push_str(&json_escape(p.chosen_source.unwrap_or("")));
    out.push_str(",\"auto_off\":");
    out.push_str(&p.auto_off_minutes.to_string());
    out.push_str(",\"auto_off_remaining_s\":");
    out.push_str(&p.auto_off_remaining_s.to_string());
    out.push_str(",\"notify_join\":");
    out.push_str(if p.notify_join { "true" } else { "false" });
    out.push_str(",\"startup\":");
    out.push_str(if p.startup { "true" } else { "false" });
    out.push_str(",\"message\":");
    out.push_str(&json_escape(p.message));
    out.push_str(",\"sources\":[");
    for (i, s) in p.sources.iter().enumerate() {
        if i > 0 {
            out.push(',');
        }
        out.push_str("{\"id\":");
        out.push_str(&json_escape(&s.id));
        out.push_str(",\"device\":");
        out.push_str(&json_escape(&s.device));
        out.push_str(",\"physical\":");
        out.push_str(if s.physical { "true" } else { "false" });
        out.push_str(",\"default\":");
        out.push_str(if s.default { "true" } else { "false" });
        out.push_str(",\"metered\":");
        out.push_str(if s.metered { "true" } else { "false" });
        out.push_str(",\"online\":");
        out.push_str(if s.online { "true" } else { "false" });
        out.push('}');
    }
    out.push_str("],\"clients\":[");
    for (i, c) in p.clients.iter().enumerate() {
        if i > 0 {
            out.push(',');
        }
        out.push_str("{\"name\":");
        out.push_str(&json_escape(&c.name));
        out.push_str(",\"address\":");
        out.push_str(&json_escape(&c.address));
        out.push_str(",\"mac\":");
        out.push_str(&json_escape(&c.mac));
        out.push('}');
    }
    out.push_str("]}");
    out
}

fn append_json_escaped_bytes(out: &mut Vec<u8>, input: &str) {
    const HEX: &[u8; 16] = b"0123456789abcdef";
    out.push(b'"');
    let mut utf8 = [0u8; 4];
    for c in input.chars() {
        match c {
            '"' => out.extend_from_slice(b"\\\""),
            '\\' => out.extend_from_slice(b"\\\\"),
            '\n' => out.extend_from_slice(b"\\n"),
            '\r' => out.extend_from_slice(b"\\r"),
            '\t' => out.extend_from_slice(b"\\t"),
            c if (c as u32) < 0x20 => {
                let code = c as usize;
                out.extend_from_slice(&[
                    b'\\',
                    b'u',
                    b'0',
                    b'0',
                    HEX[(code >> 4) & 0xF],
                    HEX[code & 0xF],
                ]);
            }
            c => {
                let s = c.encode_utf8(&mut utf8);
                out.extend_from_slice(s.as_bytes());
                wipe(&mut utf8);
            }
        }
    }
    out.push(b'"');
}

/// Encodes network credentials in a `Sensitive` buffer that is wiped on drop,
/// without allocating intermediate unscrubbed heap `String` copies of the passphrase.
pub fn encode_network_json(net: Option<&Network>) -> Sensitive {
    let mut out = Sensitive(Vec::with_capacity(256));
    if let Some(n) = net {
        let pass = n.pass.text().unwrap_or("");
        out.0.extend_from_slice(b"{\"ok\":true,\"ssid\":");
        append_json_escaped_bytes(&mut out.0, &n.ssid);
        out.0.extend_from_slice(b",\"password\":");
        append_json_escaped_bytes(&mut out.0, pass);
        out.0.extend_from_slice(b",\"band\":");
        append_json_escaped_bytes(&mut out.0, &n.band);
        out.0.extend_from_slice(b",\"sae\":");
        out.0
            .extend_from_slice(if n.sae { b"true" } else { b"false" });
        out.0.push(b'}');
    } else {
        out.0.extend_from_slice(
            b"{\"ok\":true,\"ssid\":\"\",\"password\":\"\",\"band\":\"auto\",\"sae\":false}",
        );
    }
    out
}

pub fn encode_diagnose_json(checks: &[Check]) -> String {
    let mut out = String::with_capacity(1024);
    out.push_str("{\"ok\":true,\"checks\":[");
    for (i, c) in checks.iter().enumerate() {
        if i > 0 {
            out.push(',');
        }
        out.push_str("{\"id\":");
        out.push_str(&json_escape(&c.id));
        out.push_str(",\"name\":");
        out.push_str(&json_escape(&c.name));
        out.push_str(",\"verdict\":");
        out.push_str(&json_escape(c.verdict.label()));
        out.push_str(",\"detail\":");
        out.push_str(&json_escape(&c.detail));
        out.push_str(",\"fix_label\":");
        out.push_str(&json_escape(c.fix_label.as_deref().unwrap_or("")));
        out.push_str(",\"manual_steps\":");
        out.push_str(&json_escape(c.manual_steps.as_deref().unwrap_or("")));
        out.push_str(",\"verbs\":[");
        for (j, v) in c.admin_verbs.iter().enumerate() {
            if j > 0 {
                out.push(',');
            }
            out.push_str(&json_escape(v));
        }
        out.push_str("]}");
    }
    out.push_str("]}");
    out
}

pub fn encode_result_json(ok: bool, code: u8, message: &str) -> String {
    format!(
        "{{\"ok\":{},\"code\":{},\"message\":{}}}",
        if ok { "true" } else { "false" },
        code,
        json_escape(message)
    )
}

// --- Minimal strict zero-dependency flat JSON object parser ---

#[derive(Debug)]
enum JsonVal {
    Str(String),
    Secret(Sensitive),
    Bool(bool),
    Num(u64),
    Arr(Vec<String>),
    Null,
}

struct FlatJson(Vec<(String, JsonVal)>);

impl FlatJson {
    fn get_str(&self, key: &str) -> Option<&str> {
        self.0.iter().find_map(|(k, v)| match v {
            JsonVal::Str(s) if k == key => Some(s.as_str()),
            _ => None,
        })
    }

    fn take_secret(&mut self, key: &str) -> Option<Sensitive> {
        for (k, v) in &mut self.0 {
            if k == key && matches!(v, JsonVal::Secret(_)) {
                let taken = std::mem::replace(v, JsonVal::Null);
                if let JsonVal::Secret(secret) = taken {
                    return Some(secret);
                }
            }
        }
        None
    }

    fn get_bool(&self, key: &str) -> Option<bool> {
        self.0.iter().find_map(|(k, v)| match v {
            JsonVal::Bool(b) if k == key => Some(*b),
            _ => None,
        })
    }

    fn get_u32(&self, key: &str) -> Option<u32> {
        self.0.iter().find_map(|(k, v)| match v {
            JsonVal::Num(n) if k == key => u32::try_from(*n).ok(),
            _ => None,
        })
    }

    fn get_string_array(&self, key: &str) -> Option<Vec<String>> {
        self.0.iter().find_map(|(k, v)| match v {
            JsonVal::Arr(a) if k == key => Some(a.clone()),
            _ => None,
        })
    }
}

struct Cursor<'a> {
    bytes: &'a [u8],
    pos: usize,
}

impl<'a> Cursor<'a> {
    fn new(s: &'a str) -> Self {
        Self {
            bytes: s.as_bytes(),
            pos: 0,
        }
    }

    fn skip_ws(&mut self) {
        while let Some(&b) = self.bytes.get(self.pos) {
            if b.is_ascii_whitespace() {
                self.pos += 1;
            } else {
                break;
            }
        }
    }

    fn peek(&self) -> Option<u8> {
        self.bytes.get(self.pos).copied()
    }

    fn expect(&mut self, ch: u8) -> io::Result<()> {
        self.skip_ws();
        if self.peek() == Some(ch) {
            self.pos += 1;
            Ok(())
        } else {
            Err(io::Error::new(
                io::ErrorKind::InvalidData,
                "Unexpected JSON token",
            ))
        }
    }

    fn parse_string(&mut self) -> io::Result<String> {
        self.expect(b'"')?;
        let mut out = String::new();
        while let Some(&b) = self.bytes.get(self.pos) {
            self.pos += 1;
            if b == b'"' {
                return Ok(out);
            }
            if b == b'\\' {
                let esc = *self.bytes.get(self.pos).ok_or_else(|| {
                    io::Error::new(io::ErrorKind::InvalidData, "Unterminated escape")
                })?;
                self.pos += 1;
                match esc {
                    b'"' => out.push('"'),
                    b'\\' => out.push('\\'),
                    b'/' => out.push('/'),
                    b'n' => out.push('\n'),
                    b'r' => out.push('\r'),
                    b't' => out.push('\t'),
                    b'b' => out.push('\u{0008}'),
                    b'f' => out.push('\u{000C}'),
                    b'u' => {
                        let hex = self.bytes.get(self.pos..self.pos + 4).ok_or_else(|| {
                            io::Error::new(io::ErrorKind::InvalidData, "Short unicode escape")
                        })?;
                        self.pos += 4;
                        let s = std::str::from_utf8(hex).map_err(|_| {
                            io::Error::new(io::ErrorKind::InvalidData, "Bad escape")
                        })?;
                        let code = u32::from_str_radix(s, 16)
                            .map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "Bad hex"))?;
                        let ch = char::from_u32(code).ok_or_else(|| {
                            io::Error::new(io::ErrorKind::InvalidData, "Invalid unicode scalar")
                        })?;
                        out.push(ch);
                    }
                    _ => {
                        return Err(io::Error::new(
                            io::ErrorKind::InvalidData,
                            "Invalid JSON escape",
                        ));
                    }
                }
            } else if b < 0x20 {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "Control char in JSON string",
                ));
            } else {
                // Multi-byte UTF-8 slice
                let start = self.pos - 1;
                let rest = std::str::from_utf8(&self.bytes[start..])
                    .map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "Invalid UTF-8"))?;
                let ch = rest.chars().next().unwrap();
                out.push(ch);
                self.pos = start + ch.len_utf8();
            }
        }
        Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "Unterminated JSON string",
        ))
    }

    /// Parses a JSON string directly into a scrubbed `Sensitive` byte buffer,
    /// avoiding any un-wiped heap `String` copies even on parse error.
    fn parse_sensitive_string(&mut self) -> io::Result<Sensitive> {
        self.expect(b'"')?;
        let mut out = Sensitive(Vec::new());
        let mut utf8_buf = [0u8; 4];
        while let Some(&b) = self.bytes.get(self.pos) {
            self.pos += 1;
            if b == b'"' {
                return Ok(out);
            }
            if b == b'\\' {
                let esc = *self.bytes.get(self.pos).ok_or_else(|| {
                    io::Error::new(io::ErrorKind::InvalidData, "Unterminated escape")
                })?;
                self.pos += 1;
                match esc {
                    b'"' => out.0.push(b'"'),
                    b'\\' => out.0.push(b'\\'),
                    b'/' => out.0.push(b'/'),
                    b'n' => out.0.push(b'\n'),
                    b'r' => out.0.push(b'\r'),
                    b't' => out.0.push(b'\t'),
                    b'b' => out.0.push(0x08),
                    b'f' => out.0.push(0x0C),
                    b'u' => {
                        let hex = self.bytes.get(self.pos..self.pos + 4).ok_or_else(|| {
                            io::Error::new(io::ErrorKind::InvalidData, "Short unicode escape")
                        })?;
                        self.pos += 4;
                        let s = std::str::from_utf8(hex).map_err(|_| {
                            io::Error::new(io::ErrorKind::InvalidData, "Bad escape")
                        })?;
                        let code = u32::from_str_radix(s, 16)
                            .map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "Bad hex"))?;
                        let ch = char::from_u32(code).ok_or_else(|| {
                            io::Error::new(io::ErrorKind::InvalidData, "Invalid unicode scalar")
                        })?;
                        let encoded = ch.encode_utf8(&mut utf8_buf);
                        out.0.extend_from_slice(encoded.as_bytes());
                        wipe(&mut utf8_buf);
                    }
                    _ => {
                        return Err(io::Error::new(
                            io::ErrorKind::InvalidData,
                            "Invalid JSON escape",
                        ));
                    }
                }
            } else if b < 0x20 {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "Control char in JSON string",
                ));
            } else {
                let start = self.pos - 1;
                let rest = std::str::from_utf8(&self.bytes[start..])
                    .map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "Invalid UTF-8"))?;
                let ch = rest.chars().next().unwrap();
                let end = start + ch.len_utf8();
                out.0.extend_from_slice(&self.bytes[start..end]);
                self.pos = end;
            }
        }
        Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "Unterminated JSON string",
        ))
    }

    fn parse_value(&mut self) -> io::Result<JsonVal> {
        self.skip_ws();
        match self.peek() {
            Some(b'"') => Ok(JsonVal::Str(self.parse_string()?)),
            Some(b't') if self.bytes[self.pos..].starts_with(b"true") => {
                self.pos += 4;
                Ok(JsonVal::Bool(true))
            }
            Some(b'f') if self.bytes[self.pos..].starts_with(b"false") => {
                self.pos += 5;
                Ok(JsonVal::Bool(false))
            }
            Some(b'n') if self.bytes[self.pos..].starts_with(b"null") => {
                self.pos += 4;
                Ok(JsonVal::Null)
            }
            Some(b'[') => {
                self.pos += 1;
                let mut items = Vec::new();
                self.skip_ws();
                if self.peek() == Some(b']') {
                    self.pos += 1;
                    return Ok(JsonVal::Arr(items));
                }
                loop {
                    items.push(self.parse_string()?);
                    self.skip_ws();
                    match self.peek() {
                        Some(b',') => {
                            self.pos += 1;
                        }
                        Some(b']') => {
                            self.pos += 1;
                            break;
                        }
                        _ => {
                            return Err(io::Error::new(
                                io::ErrorKind::InvalidData,
                                "Malformed JSON array",
                            ));
                        }
                    }
                }
                Ok(JsonVal::Arr(items))
            }
            Some(b'0'..=b'9') => {
                let start = self.pos;
                while self.peek().is_some_and(|b| b.is_ascii_digit()) {
                    self.pos += 1;
                }
                let s = std::str::from_utf8(&self.bytes[start..self.pos])
                    .map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "Invalid number"))?;
                let num = s
                    .parse::<u64>()
                    .map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "Number overflow"))?;
                Ok(JsonVal::Num(num))
            }
            _ => Err(io::Error::new(
                io::ErrorKind::InvalidData,
                "Unsupported JSON value",
            )),
        }
    }
}

fn parse_flat_json_object(input: &str) -> io::Result<FlatJson> {
    let mut cur = Cursor::new(input);
    cur.expect(b'{')?;
    let mut entries = Vec::new();
    cur.skip_ws();
    if cur.peek() == Some(b'}') {
        cur.pos += 1;
        cur.skip_ws();
        if cur.pos != cur.bytes.len() {
            return Err(io::Error::new(io::ErrorKind::InvalidData, "Trailing JSON"));
        }
        return Ok(FlatJson(entries));
    }
    loop {
        let key = cur.parse_string()?;
        cur.expect(b':')?;
        let val = if key == "password" || key == "passphrase" {
            cur.skip_ws();
            if cur.peek() == Some(b'"') {
                JsonVal::Secret(cur.parse_sensitive_string()?)
            } else {
                cur.parse_value()?
            }
        } else {
            cur.parse_value()?
        };
        entries.push((key, val));
        cur.skip_ws();
        match cur.peek() {
            Some(b',') => cur.pos += 1,
            Some(b'}') => {
                cur.pos += 1;
                break;
            }
            _ => {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "Expected ',' or '}' in JSON object",
                ));
            }
        }
    }
    cur.skip_ws();
    if cur.pos != cur.bytes.len() {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "Trailing bytes after JSON object",
        ));
    }
    Ok(FlatJson(entries))
}

#[cfg(target_os = "linux")]
mod unix_ipc {
    use super::*;
    use crate::system::{current_euid, is_effective_root};
    use std::fs;
    use std::io::{Read, Write};
    use std::os::fd::AsRawFd;
    use std::os::unix::fs::{FileTypeExt, MetadataExt, PermissionsExt};
    use std::os::unix::net::{UnixListener, UnixStream};
    use std::time::Duration;

    const SOL_SOCKET: i32 = 1;
    const SO_PEERCRED: i32 = 17;

    #[repr(C)]
    #[derive(Clone, Copy)]
    struct UCred {
        pid: i32,
        uid: u32,
        gid: u32,
    }

    unsafe extern "C" {
        fn getsockopt(
            sockfd: i32,
            level: i32,
            optname: i32,
            optval: *mut std::ffi::c_void,
            optlen: *mut u32,
        ) -> i32;
    }

    pub fn verify_peer_same_uid(stream: &UnixStream) -> io::Result<()> {
        let mut cred = UCred {
            pid: 0,
            uid: u32::MAX,
            gid: u32::MAX,
        };
        let mut len = std::mem::size_of::<UCred>() as u32;
        // SAFETY: `cred` is properly aligned and `len` matches its exact byte size.
        let rc = unsafe {
            getsockopt(
                stream.as_raw_fd(),
                SOL_SOCKET,
                SO_PEERCRED,
                (&mut cred as *mut UCred).cast(),
                &mut len,
            )
        };
        if rc != 0 || len as usize != std::mem::size_of::<UCred>() {
            return Err(io::Error::last_os_error());
        }
        if cred.uid != current_euid() {
            return Err(io::Error::new(
                io::ErrorKind::PermissionDenied,
                "IPC peer UID mismatch",
            ));
        }
        Ok(())
    }

    pub struct IpcServer {
        listener: UnixListener,
        path: PathBuf,
    }

    impl IpcServer {
        /// Binds an owner-only Unix domain socket at `path`.
        /// Refuses to listen when running as root (`geteuid() == 0`).
        pub fn bind(path: &Path) -> io::Result<Self> {
            if is_effective_root() {
                return Err(io::Error::new(
                    io::ErrorKind::PermissionDenied,
                    "Refusing to open IPC socket as root",
                ));
            }
            let parent = path.parent().ok_or_else(|| {
                io::Error::new(io::ErrorKind::InvalidInput, "Socket path has no parent")
            })?;
            if !parent.exists() {
                fs::create_dir_all(parent)?;
                fs::set_permissions(parent, fs::Permissions::from_mode(0o700))?;
            }
            let parent_meta = fs::symlink_metadata(parent)?;
            if !parent_meta.is_dir()
                || parent_meta.file_type().is_symlink()
                || parent_meta.uid() != current_euid()
            {
                return Err(io::Error::new(
                    io::ErrorKind::PermissionDenied,
                    "Socket parent directory is not owned by the current user",
                ));
            }
            let _ = fs::set_permissions(parent, fs::Permissions::from_mode(0o700));

            if let Ok(meta) = fs::symlink_metadata(path) {
                if !meta.file_type().is_socket() || meta.uid() != current_euid() {
                    return Err(io::Error::new(
                        io::ErrorKind::PermissionDenied,
                        "Existing socket path is not a user-owned socket",
                    ));
                }
                if UnixStream::connect(path).is_ok() {
                    return Err(io::Error::new(
                        io::ErrorKind::AddrInUse,
                        "Another One Click Hotspot instance is already listening",
                    ));
                }
                fs::remove_file(path)?;
            }

            let listener = UnixListener::bind(path)?;
            fs::set_permissions(path, fs::Permissions::from_mode(0o600))?;
            listener.set_nonblocking(true)?;
            Ok(Self {
                listener,
                path: path.to_path_buf(),
            })
        }

        /// Polls and handles one pending connection if available.
        pub fn poll_once<F>(&self, mut handler: F) -> io::Result<bool>
        where
            F: FnMut(IpcRequest) -> IpcReply,
        {
            match self.listener.accept() {
                Ok((mut stream, _)) => {
                    let _ = stream.set_nonblocking(false);
                    let _ = stream.set_read_timeout(Some(Duration::from_secs(1)));
                    let _ = stream.set_write_timeout(Some(Duration::from_secs(2)));
                    if verify_peer_same_uid(&stream).is_err() {
                        return Ok(true);
                    }
                    let mut first = [0u8; 1];
                    if stream.read_exact(&mut first).is_err() {
                        return Ok(true);
                    }
                    if is_valid_binary_cmd(first[0]) {
                        let reply = handler(IpcRequest::Binary(first[0]));
                        let byte = match reply {
                            IpcReply::Byte(b) => b,
                            IpcReply::Json(_) | IpcReply::SecretJson(_) => REPLY_FAILED,
                        };
                        let _ = stream.write_all(&[byte]);
                        let _ = stream.flush();
                    } else if first[0] == b'{' {
                        let mut buf = Vec::with_capacity(256);
                        buf.push(first[0]);
                        let mut chunk = [0u8; 256];
                        while buf.len() < MAX_JSON_LINE {
                            match stream.read(&mut chunk) {
                                Ok(0) => break,
                                Ok(n) => {
                                    let take = n.min(MAX_JSON_LINE - buf.len());
                                    if let Some(nl) = chunk[..take].iter().position(|&b| b == b'\n')
                                    {
                                        buf.extend_from_slice(&chunk[..nl]);
                                        break;
                                    }
                                    buf.extend_from_slice(&chunk[..take]);
                                }
                                Err(_) => break,
                            }
                        }
                        wipe(&mut chunk);
                        let req_result = parse_json_request_and_wipe(&mut buf);

                        match req_result {
                            Ok(req) => match handler(req) {
                                IpcReply::Json(mut line) => {
                                    line.push('\n');
                                    let _ = stream.write_all(line.as_bytes());
                                    let _ = stream.flush();
                                }
                                IpcReply::SecretJson(mut secret) => {
                                    secret.0.push(b'\n');
                                    let _ = stream.write_all(secret.as_bytes());
                                    let _ = stream.flush();
                                }
                                IpcReply::Byte(b) => {
                                    let mut line = encode_result_json(b == REPLY_OK, b, "");
                                    line.push('\n');
                                    let _ = stream.write_all(line.as_bytes());
                                    let _ = stream.flush();
                                }
                            },
                            Err(_) => {
                                let mut line =
                                    encode_result_json(false, REPLY_FAILED, "Invalid request");
                                line.push('\n');
                                let _ = stream.write_all(line.as_bytes());
                                let _ = stream.flush();
                            }
                        }
                    } else {
                        let _ = stream.write_all(&[REPLY_FAILED]);
                    }
                    Ok(true)
                }
                Err(e) if e.kind() == io::ErrorKind::WouldBlock => Ok(false),
                Err(e) => Err(e),
            }
        }
    }

    impl Drop for IpcServer {
        fn drop(&mut self) {
            let _ = fs::remove_file(&self.path);
        }
    }

    pub enum IpcReply {
        Byte(u8),
        Json(String),
        SecretJson(Sensitive),
    }

    /// Sends a single-byte binary command to a running same-UID daemon instance.
    pub fn send_binary(path: &Path, cmd: u8, timeout: Duration) -> io::Result<u8> {
        let mut stream = UnixStream::connect(path)?;
        stream.set_read_timeout(Some(timeout))?;
        stream.set_write_timeout(Some(Duration::from_secs(2)))?;
        verify_peer_same_uid(&stream)?;
        stream.write_all(&[cmd])?;
        stream.flush()?;
        let mut reply = [0u8; 1];
        stream.read_exact(&mut reply)?;
        Ok(reply[0])
    }
}

#[cfg(target_os = "linux")]
pub use unix_ipc::{IpcReply, IpcServer, send_binary, verify_peer_same_uid};

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn socket_path_rejects_relative_and_traversal() {
        assert!(socket_path_from_runtime_dir("").is_err());
        assert!(socket_path_from_runtime_dir("relative/dir").is_err());
        assert!(socket_path_from_runtime_dir("/run/user/1000/../0").is_err());
        #[cfg(unix)]
        {
            let p = socket_path_from_runtime_dir("/run/user/1000").unwrap();
            assert_eq!(p, PathBuf::from("/run/user/1000/oneclick-hotspot.sock"));
        }
    }

    #[test]
    fn json_protocol_parses_all_commands_and_escapes_cleanly() {
        assert_eq!(
            parse_json_request(r#"{"cmd":"status"}"#).unwrap(),
            IpcRequest::Status
        );
        assert_eq!(
            parse_json_request(r#"{"cmd":"on","allow_metered":true}"#).unwrap(),
            IpcRequest::On {
                allow_metered: true
            }
        );
        assert_eq!(
            parse_json_request(r#"{"cmd":"fix","verbs":["enable-nm","unblock-wifi"]}"#).unwrap(),
            IpcRequest::Fix {
                verbs: vec!["enable-nm".to_owned(), "unblock-wifi".to_owned()]
            }
        );
        let save = parse_json_request(
            r#"{"cmd":"save","ssid":"Lab \"AP\"","password":"abcd-efgh-2345-6789","band":"5ghz","sae":true,"source":"Wired"}"#,
        )
        .unwrap();
        match save {
            IpcRequest::Save {
                ssid,
                password,
                band,
                sae,
                source,
            } => {
                assert_eq!(ssid, "Lab \"AP\"");
                assert_eq!(password.text().unwrap(), "abcd-efgh-2345-6789");
                assert_eq!(band, "5ghz");
                assert!(sae);
                assert_eq!(source.as_deref(), Some("Wired"));
            }
            other => panic!("unexpected: {other:?}"),
        }

        // Malformed inputs rejected
        assert!(parse_json_request(r#"{"cmd":"unknown"}"#).is_err());
        assert!(parse_json_request("not json").is_err());
    }

    #[test]
    fn sensitive_json_parsing_handles_passphrase_and_wipes_raw_line() {
        let mut raw = br#"{"cmd":"save","ssid":"Net","passphrase":"sec\u0072et\"123","band":"auto","sae":false}"#.to_vec();
        let req = parse_json_request_and_wipe(&mut raw).unwrap();
        assert!(raw.iter().all(|&b| b == 0), "raw IPC buffer must be wiped");
        match req {
            IpcRequest::Save { password, .. } => {
                assert_eq!(password.text().unwrap(), "secret\"123");
            }
            other => panic!("unexpected: {other:?}"),
        }

        // Buffer is also wiped when parsing fails.
        let mut bad = br#"{"cmd":"save","password":"unterminated"#.to_vec();
        assert!(parse_json_request_and_wipe(&mut bad).is_err());
        assert!(
            bad.iter().all(|&b| b == 0),
            "raw IPC buffer must be wiped even on parse failure"
        );

        let net = Network {
            ssid: "Cafe \"AP\"".to_owned(),
            pass: Sensitive::from("p\\a\"ss1234".to_owned()),
            sae: true,
            band: "5ghz".to_owned(),
        };
        let encoded = encode_network_json(Some(&net));
        let text = encoded.text().unwrap();
        assert!(text.contains(r#""ssid":"Cafe \"AP\"""#));
        assert!(text.contains(r#""password":"p\\a\"ss1234""#));
        assert!(text.contains(r#""sae":true"#));
    }

    #[test]
    fn status_json_never_contains_passphrase_and_encodes_clients() {
        let sources = vec![Source {
            id: "Wired".to_owned(),
            device: "eth0".to_owned(),
            physical: true,
            default: true,
            metered: false,
            online: true,
        }];
        let clients = vec![Client {
            mac: "AA:BB:CC:DD:EE:FF".to_owned(),
            name: "Phone".to_owned(),
            address: "10.42.0.10".to_owned(),
        }];
        let json = encode_status_json(&StatusPayload {
            state: State::On,
            clients: &clients,
            max_clients: 8,
            sources: &sources,
            chosen_source: Some("Wired"),
            ssid: "MyHotspot",
            band: "5ghz",
            sae: true,
            has_password: true,
            auto_off_minutes: 60,
            auto_off_remaining_s: 3500,
            notify_join: true,
            startup: false,
            message: "Hotspot is on.",
        });
        assert!(json.contains("\"state\":\"on\""));
        assert!(json.contains("\"has_password\":true"));
        assert!(!json.contains("\"password\""));
        assert!(json.contains("\"Phone\""));
    }
}
