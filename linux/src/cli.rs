use crate::platform::State;

pub const VERSION: &str = env!("CARGO_PKG_VERSION");

pub const HELP: &str = "Usage: oneclick-hotspot [--status | --on | --off | --toggle | --tray | --diagnose | --qr | --json | --admin VERB... | --version | --help]";

pub const MAX_ARGS: usize = 32;
pub const MAX_ADMIN_VERBS: usize = 16;

pub const VERBS: [&str; 4] = [
    "enable-nm",
    "unblock-wifi",
    "disable-wifi-powersave",
    "allow-hotspot-firewall",
];

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(i32)]
pub enum Exit {
    Ok = 0,
    Error = 1,
    InvalidArgs = 2,
    Off = 3,
    MeteredConsentRequired = 4,
    BusyOrElevated = 5,
    Failed = 6,
}

impl Exit {
    pub fn code(self) -> i32 {
        self as i32
    }
}

#[derive(Debug, PartialEq, Eq)]
pub enum Action<'a> {
    Gui,
    Tray,
    Status,
    On,
    Off,
    Toggle,
    Diagnose,
    Qr,
    Json,
    Version,
    Help,
    Admin(&'a [String]),
    Invalid,
}

/// Validates an `--admin` repair verb batch before any privileged operation runs.
/// Rejects empty, oversized (>16), unknown, or duplicate verbs.
pub fn valid_batch<T: AsRef<str>>(verbs: &[T]) -> bool {
    (1..=MAX_ADMIN_VERBS).contains(&verbs.len())
        && verbs.iter().enumerate().all(|(i, verb)| {
            let v = verb.as_ref();
            VERBS.contains(&v) && !verbs[..i].iter().any(|prev| prev.as_ref() == v)
        })
}

pub fn parse(args: &[String]) -> Action<'_> {
    use Action::*;
    if args.is_empty() {
        return Gui;
    }
    if args.len() > MAX_ARGS || args.iter().any(|a| a.is_empty()) {
        return Invalid;
    }
    if args[0] == "--admin" {
        return Admin(&args[1..]);
    }
    if args.len() != 1 {
        return Invalid;
    }
    match args[0].to_ascii_lowercase().as_str() {
        "--on" => On,
        "--off" => Off,
        "--toggle" => Toggle,
        "--status" => Status,
        "--tray" => Tray,
        "--diagnose" => Diagnose,
        "--qr" => Qr,
        "--json" => Json,
        "--version" => Version,
        "--help" => Help,
        _ => Invalid,
    }
}

pub fn format_status(state: State, clients: i32, max: i32) -> String {
    format!(
        "state={} clients={} max={}",
        state.name(),
        clients.max(0),
        if max <= 0 { 8 } else { max }
    )
}

pub fn status_exit(state: State) -> Exit {
    match state {
        State::On => Exit::Ok,
        State::Off => Exit::Off,
        _ => Exit::Error,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn s(items: &[&str]) -> Vec<String> {
        items.iter().map(|v| (*v).to_owned()).collect()
    }

    #[test]
    fn parse_recognizes_all_valid_flags_and_rejects_invalid() {
        assert_eq!(parse(&[]), Action::Gui);
        assert_eq!(parse(&s(&["--status"])), Action::Status);
        assert_eq!(parse(&s(&["--STATUS"])), Action::Status);
        assert_eq!(parse(&s(&["--on"])), Action::On);
        assert_eq!(parse(&s(&["--off"])), Action::Off);
        assert_eq!(parse(&s(&["--toggle"])), Action::Toggle);
        assert_eq!(parse(&s(&["--tray"])), Action::Tray);
        assert_eq!(parse(&s(&["--diagnose"])), Action::Diagnose);
        assert_eq!(parse(&s(&["--qr"])), Action::Qr);
        assert_eq!(parse(&s(&["--json"])), Action::Json);
        assert_eq!(parse(&s(&["--version"])), Action::Version);
        assert_eq!(parse(&s(&["--help"])), Action::Help);

        let admin_args = s(&["--admin", "enable-nm", "unblock-wifi"]);
        assert_eq!(parse(&admin_args), Action::Admin(&admin_args[1..]));

        // --admin is case-sensitive to match CliPipe.cs
        assert_eq!(parse(&s(&["--ADMIN", "enable-nm"])), Action::Invalid);
        // Reject unknown switches, empty args, and extra args
        assert_eq!(parse(&s(&["--bogus"])), Action::Invalid);
        assert_eq!(parse(&s(&["--on", "--off"])), Action::Invalid);
        assert_eq!(parse(&s(&[""])), Action::Invalid);
        assert_eq!(parse(&s(&["--admin", ""])), Action::Invalid);
        let too_many: Vec<String> = (0..=MAX_ARGS).map(|_| "--on".to_owned()).collect();
        assert_eq!(parse(&too_many), Action::Invalid);
    }

    #[test]
    fn valid_batch_enforces_allowlist_uniqueness_and_bounds() {
        assert!(!valid_batch::<&str>(&[]));
        assert!(valid_batch(&["enable-nm"]));
        assert!(valid_batch(&VERBS));
        assert!(!valid_batch(&["enable-nm", "enable-nm"]));
        assert!(!valid_batch(&["unknown-verb"]));
        assert!(!valid_batch(&["enable-nm", "rm -rf /"]));
        let oversized = vec!["enable-nm"; MAX_ADMIN_VERBS + 1];
        assert!(!valid_batch(&oversized));
    }

    #[test]
    fn format_status_and_exit_codes_match_windows_parity() {
        assert_eq!(format_status(State::On, 2, 10), "state=on clients=2 max=10");
        assert_eq!(
            format_status(State::Off, -5, 0),
            "state=off clients=0 max=8"
        );
        assert_eq!(
            format_status(State::Starting, 0, -1),
            "state=starting clients=0 max=8"
        );
        assert_eq!(
            format_status(State::Stopping, 1, 8),
            "state=stopping clients=1 max=8"
        );
        assert_eq!(
            format_status(State::Error, 0, 8),
            "state=error clients=0 max=8"
        );
        assert_eq!(
            format_status(State::Unknown, 0, 8),
            "state=unknown clients=0 max=8"
        );

        assert_eq!(status_exit(State::On), Exit::Ok);
        assert_eq!(status_exit(State::Off), Exit::Off);
        assert_eq!(status_exit(State::Starting), Exit::Error);
        assert_eq!(status_exit(State::Error), Exit::Error);
        assert_eq!(status_exit(State::Unknown), Exit::Error);

        assert_eq!(Exit::Ok.code(), 0);
        assert_eq!(Exit::Error.code(), 1);
        assert_eq!(Exit::InvalidArgs.code(), 2);
        assert_eq!(Exit::Off.code(), 3);
        assert_eq!(Exit::MeteredConsentRequired.code(), 4);
        assert_eq!(Exit::BusyOrElevated.code(), 5);
        assert_eq!(Exit::Failed.code(), 6);
    }
}
