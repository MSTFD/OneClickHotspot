// Typed Windows SDK bindings; the host does not parse native memory layouts.
use crate::{INVALID, guarded, input, overlaps_gateway};
use std::{
    collections::HashMap,
    mem::{offset_of, size_of},
    net::Ipv4Addr,
    ptr::{null, null_mut},
    slice,
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Devices::{DeviceAndDriverInstallation::*, Properties::*},
    Foundation::*,
    NetworkManagement::{IpHelper::*, WiFi::*},
    Networking::WinSock::{AF_INET, NlnsDelay, NlnsPermanent, NlnsProbe, NlnsReachable, NlnsStale},
    System::{Registry::*, Services::*, Time::*},
};
use windows_sys::core::GUID;

fn failure(error: u32) -> i32 {
    // SetupAPI also returns high-bit error codes. Never turn them into success.
    -(error.max(1) as i32).saturating_abs()
}
fn last_error() -> i32 {
    failure(unsafe { GetLastError() })
}
fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain(Some(0)).collect()
}
fn string(value: &[u16]) -> String {
    String::from_utf16_lossy(&value[..value.iter().position(|c| *c == 0).unwrap_or(value.len())])
}
pub(crate) fn copy_text<const N: usize>(destination: &mut [u16; N], value: &str) {
    if N == 0 {
        return;
    }
    let mut pos = 0;
    let mut buf = [0u16; 2];
    for c in value.chars() {
        let encoded = c.encode_utf16(&mut buf);
        if pos + encoded.len() > N - 1 {
            break;
        }
        destination[pos..pos + encoded.len()].copy_from_slice(encoded);
        pos += encoded.len();
    }
    destination[pos] = 0;
}
pub(crate) fn guid_text(g: &GUID) -> String {
    fn hex(out: &mut [u8], bytes: &[u8]) {
        const HEX: &[u8; 16] = b"0123456789abcdef";
        let (pairs, _) = out.as_chunks_mut::<2>();
        for (pair, &byte) in pairs.iter_mut().zip(bytes) {
            pair[0] = HEX[(byte >> 4) as usize];
            pair[1] = HEX[(byte & 15) as usize];
        }
    }

    let mut text = [b'-'; 36];
    hex(&mut text[..8], &g.data1.to_be_bytes());
    hex(&mut text[9..13], &g.data2.to_be_bytes());
    hex(&mut text[14..18], &g.data3.to_be_bytes());
    hex(&mut text[19..23], &g.data4[..2]);
    hex(&mut text[24..], &g.data4[2..]);
    String::from_utf8(text.to_vec()).unwrap_or_default()
}

// Win32 describes trailing arrays as [T; 1] even when a table has zero rows.
// Never form a reference to that placeholder. The owning API must provide
// count initialized entries and keep the allocation alive for the borrow.
unsafe fn table_rows<'a, T>(rows: *const [T; 1], count: u32) -> Result<&'a [T], i32> {
    if count == 0 {
        return Ok(&[]);
    }
    let count = count as usize;
    if rows.is_null() || !rows.is_aligned() || std::alloc::Layout::array::<T>(count).is_err() {
        return Err(-13);
    }
    Ok(unsafe { slice::from_raw_parts(rows.cast::<T>(), count) })
}

#[test]
fn variable_length_tables_check_empty_and_invalid_storage() {
    let rows = [1u32, 2];
    unsafe {
        assert!(table_rows::<u32>(null(), 0).unwrap().is_empty());
        assert!(table_rows::<u32>(null(), 1).is_err());
        assert!(table_rows::<u32>(rows.as_ptr().byte_add(1).cast(), 1).is_err());
        assert_eq!(table_rows::<u32>(rows.as_ptr().cast(), 2).unwrap(), &rows);
    }
}

// The V2 IP Helper APIs allocate variable-length tables with the same ownership.
struct MibTable<T>(*mut T);
impl<T> Drop for MibTable<T> {
    fn drop(&mut self) {
        unsafe { FreeMibTable(self.0.cast()) }
    }
}
impl<T> MibTable<T> {
    fn read(get: impl FnOnce(*mut *mut T) -> u32) -> Result<Self, i32> {
        let mut table = null_mut();
        let error = get(&mut table);
        if error != 0 {
            Err(failure(error))
        } else if table.is_null() {
            Err(-31)
        } else {
            let owned = Self(table);
            if !table.is_aligned() {
                return Err(-13);
            }
            Ok(owned)
        }
    }
}

fn interfaces() -> Result<MibTable<MIB_IF_TABLE2>, i32> {
    MibTable::read(|table| unsafe { GetIfTable2(table) })
}
impl MibTable<MIB_IF_TABLE2> {
    fn rows(&self) -> Result<&[MIB_IF_ROW2], i32> {
        unsafe { table_rows(&raw const (*self.0).Table, (*self.0).NumEntries) }
    }
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct AdapterKind {
    pub guid: GUID,
    pub kind: u32,
    pub flags: u32,
}

struct Interface {
    adapter: AdapterKind,
    luid: u64,
    index: u32,
}

const VPN_TUNNEL: u32 = 5;
const HARDWARE: u32 = 1;

pub(crate) fn classify_adapter(row: &MIB_IF_ROW2, driver: &Driver) -> (u32, u32) {
    let hardware = row.InterfaceAndOperStatusFlags._bitfield & 1 != 0;
    if driver.service.eq_ignore_ascii_case("vwifimp")
        || (!hardware && row.Type == IF_TYPE_IEEE80211)
    {
        return (6, 2);
    }
    let names = [
        driver.service.as_str(),
        &driver.matching_id,
        &driver.name,
        &driver.description,
        &string(&row.Alias),
        &string(&row.Description),
    ]
    .join(" ")
    .to_ascii_lowercase();
    let has = |patterns: &[&str]| patterns.iter().any(|p| names.contains(p));
    let tunnel_type = |t| matches!(t, IF_TYPE_TUNNEL | IF_TYPE_PPP | IF_TYPE_PROP_VIRTUAL);
    if row.TunnelType != 0
        || tunnel_type(row.Type)
        || driver.if_type.is_some_and(tunnel_type)
        || has(&[
            "wintun",
            "wireguard",
            "tailscale",
            "tap0901",
            "tap-windows",
            "zttap",
            "zerotier",
            "openvpn",
            "anyconnect",
            "globalprotect",
            "nordlynx",
            "mullvad",
            "protonvpn",
            "proton vpn",
            "cloudflarewarp",
            "cloudflare warp",
            "forti",
        ])
        || names
            .split(|c: char| !c.is_ascii_alphanumeric())
            .any(|word| word == "tap")
    {
        return (VPN_TUNNEL, 8);
    }
    if driver.service.eq_ignore_ascii_case("bthpan")
        || has(&[
            "rndis",
            "remote ndis",
            "apple mobile device ethernet",
            "applenet",
            "netaapl",
            "usbncm",
            "usb ncm",
            "cdc ncm",
            "cdc-ncm",
        ])
        || (driver.enumerator.eq_ignore_ascii_case("usb") && has(&["ncm"]))
    {
        return (2, HARDWARE);
    }
    let hyper_v = driver.service.eq_ignore_ascii_case("vms_mp");
    if has(&[
        "docker",
        "vmnet",
        "virtualbox host-only",
        "vboxnetadp",
        "vethernet (wsl",
        "vethernet (default switch",
    ]) || ((hyper_v || has(&["vethernet ("]))
        && (has(&[
            "wsl",
            "default switch",
            "internal",
            "private",
            "nat switch",
            "winnat",
        ]) || names
            .split(|c: char| !c.is_ascii_alphanumeric())
            .any(|word| word == "nat")))
    {
        return (4, 4);
    }
    if hyper_v {
        return (3, HARDWARE);
    }
    let physical_type = |t| {
        matches!(
            t,
            IF_TYPE_ETHERNET_CSMACD | IF_TYPE_IEEE80211 | IF_TYPE_WWANPP | IF_TYPE_WWANPP2
        )
    };
    if row.InterfaceAndOperStatusFlags._bitfield & 2 == 0 // FilterInterface
        && !driver.virtual_device()
        && !has(&["virtual", "wi-fi direct"])
        && (hardware
            || driver
                .characteristics
                .is_some_and(|c| c & NCF_PHYSICAL != 0))
        && (physical_type(row.Type)
            || driver.if_type.is_some_and(physical_type)
            || matches!(driver.medium, Some(1 | 8 | 9 | 14))
            || matches!(row.PhysicalMediumType, 1 | 8 | 9 | 14))
    {
        return (1, HARDWARE);
    }
    (0, 0)
}

fn classified_interfaces() -> Result<Vec<Interface>, i32> {
    let table = interfaces()?;
    let mut drivers = HashMap::new();
    network_devices(|_, _, driver| {
        if !driver.id.is_empty() {
            drivers.insert(driver.id.clone(), driver);
        }
    })?;
    let unknown = Driver::default();
    Ok(table
        .rows()?
        .iter()
        .map(|row| {
            let driver = drivers
                .get(&guid_text(&row.InterfaceGuid))
                .unwrap_or(&unknown);
            let (kind, flags) = classify_adapter(row, driver);
            Interface {
                adapter: AdapterKind {
                    guid: row.InterfaceGuid,
                    kind,
                    flags,
                },
                luid: unsafe { row.InterfaceLuid.Value },
                index: row.InterfaceIndex,
            }
        })
        .collect())
}

unsafe fn write_adapters<T>(
    output: *mut T,
    capacity: u32,
    select: impl Fn(AdapterKind) -> Option<T>,
) -> i32 {
    if output.is_null() || !output.is_aligned() || capacity > 4096 {
        return INVALID;
    }
    let interfaces = match classified_interfaces() {
        Ok(rows) => rows,
        Err(e) => return e,
    };
    let rows: Vec<_> = interfaces
        .into_iter()
        .filter_map(|r| select(r.adapter))
        .collect();
    if rows.len() > capacity as usize {
        return -122;
    }
    let count = rows.len();
    for (i, row) in rows.into_iter().enumerate() {
        unsafe { output.add(i).write(row) };
    }
    count as i32
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_adapter_kinds(output: *mut AdapterKind, capacity: u32) -> i32 {
    guarded(|| unsafe { write_adapters(output, capacity, Some) })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_hardware_guids(output: *mut GUID, capacity: u32) -> i32 {
    guarded(|| unsafe {
        write_adapters(output, capacity, |a| {
            (a.flags & HARDWARE != 0).then_some(a.guid)
        })
    })
}

unsafe fn ipv4_input(data: *const u8, len: u32) -> Result<Ipv4Addr, i32> {
    let bytes = unsafe { input(data, len, 64) }?;
    std::str::from_utf8(bytes)
        .map_err(|_| INVALID)?
        .parse()
        .map_err(|_| INVALID)
}

pub(crate) struct Route {
    pub network: Ipv4Addr,
    pub prefix: u8,
    pub metric: u64,
    pub vpn_index: Option<u32>,
}

pub(crate) fn vpn_route_flags(gateway: Ipv4Addr, routes: impl IntoIterator<Item = Route>) -> i32 {
    let mut best = u64::MAX;
    let mut vpn_default = false;
    let mut halves = HashMap::<u32, u8>::new();
    let mut overlap = false;
    for route in routes {
        if route.prefix == 0 && route.network.is_unspecified() {
            if route.metric < best {
                best = route.metric;
                vpn_default = false;
            }
            vpn_default |= route.metric == best && route.vpn_index.is_some();
        } else if let Some(index) = route.vpn_index {
            match route.prefix {
                1 if route.network.is_unspecified() => *halves.entry(index).or_default() |= 1,
                1 if route.network.octets() == [128, 0, 0, 0] => {
                    *halves.entry(index).or_default() |= 2
                }
                2..=32 => overlap |= overlaps_gateway(route.network, route.prefix.into(), gateway),
                _ => {}
            }
        }
    }
    i32::from(vpn_default || halves.values().any(|&bits| bits == 3)) | (i32::from(overlap) << 1)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_vpn_routes(gateway: *const u8, len: u32) -> i32 {
    guarded(|| {
        let Ok(gateway) = (unsafe { ipv4_input(gateway, len) }) else {
            return INVALID;
        };
        let interfaces = match classified_interfaces() {
            Ok(rows) => rows,
            Err(e) => return e,
        };
        let table = match MibTable::read(|p| unsafe { GetIpForwardTable2(AF_INET, p) }) {
            Ok(table) => table,
            Err(e) if e == -(ERROR_NO_DATA as i32) => return 0,
            Err(e) => return e,
        };
        let rows = match unsafe { table_rows(&raw const (*table.0).Table, (*table.0).NumEntries) } {
            Ok(rows) => rows,
            Err(e) => return e,
        };
        let mut routes = Vec::with_capacity(rows.len());
        for row in rows {
            let luid = unsafe { row.InterfaceLuid.Value };
            let vpn_index = interfaces
                .iter()
                .find(|i| {
                    i.adapter.kind == VPN_TUNNEL
                        && if luid != 0 && i.luid != 0 {
                            luid == i.luid
                        } else {
                            row.InterfaceIndex == i.index
                        }
                })
                .map(|i| i.index);
            let prefix = row.DestinationPrefix.PrefixLength;
            let mut metric = u64::from(row.Metric);
            if prefix == 0 {
                // The route table stores an offset from the interface metric.
                let mut interface = MIB_IPINTERFACE_ROW {
                    Family: AF_INET,
                    InterfaceLuid: row.InterfaceLuid,
                    InterfaceIndex: row.InterfaceIndex,
                    ..Default::default()
                };
                let error = unsafe { GetIpInterfaceEntry(&mut interface) };
                if error != 0 {
                    return failure(error);
                }
                metric += u64::from(interface.Metric);
            } else if vpn_index.is_none() {
                continue;
            }
            let address = unsafe { row.DestinationPrefix.Prefix.Ipv4.sin_addr.S_un.S_addr };
            routes.push(Route {
                network: Ipv4Addr::from(address.to_ne_bytes()),
                prefix,
                metric,
                vpn_index,
            });
        }
        vpn_route_flags(gateway, routes)
    })
}

#[repr(C)]
#[derive(Default)]
pub struct Service {
    exists: u32,
    running: u32,
    exit_code: u32,
    start_mode: u32,
    delayed: u32,
}
struct ServiceHandle(SC_HANDLE);
impl Drop for ServiceHandle {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe {
                CloseServiceHandle(self.0);
            }
        }
    }
}

unsafe fn wide_argument(data: *const u16, len: u32, limit: u32) -> Result<Vec<u16>, i32> {
    if data.is_null() || !data.is_aligned() || !(1..=limit).contains(&len) {
        return Err(INVALID);
    }
    let value = unsafe { slice::from_raw_parts(data, len as usize) };
    if value.contains(&0) {
        return Err(INVALID);
    }
    Ok(value.iter().copied().chain(Some(0)).collect())
}

fn open_service(name: &[u16], access: u32) -> Result<ServiceHandle, i32> {
    if name.last() != Some(&0) {
        return Err(INVALID);
    }
    let manager = ServiceHandle(unsafe { OpenSCManagerW(null(), null(), SC_MANAGER_CONNECT) });
    if manager.0.is_null() {
        return Err(last_error());
    }
    let service = ServiceHandle(unsafe { OpenServiceW(manager.0, name.as_ptr(), access) });
    if service.0.is_null() {
        return Err(last_error());
    }
    Ok(service)
}

fn query_status(service: &ServiceHandle) -> Result<SERVICE_STATUS_PROCESS, i32> {
    let mut status = SERVICE_STATUS_PROCESS::default();
    let mut needed = 0;
    if unsafe {
        QueryServiceStatusEx(
            service.0,
            SC_STATUS_PROCESS_INFO,
            (&mut status as *mut SERVICE_STATUS_PROCESS).cast(),
            size_of::<SERVICE_STATUS_PROCESS>() as u32,
            &mut needed,
        )
    } == 0
    {
        return Err(last_error());
    }
    Ok(status)
}

fn service_status(
    name: &[u16],
    access: u32,
) -> Result<(ServiceHandle, SERVICE_STATUS_PROCESS), i32> {
    let service = open_service(name, SERVICE_QUERY_STATUS | access)?;
    let status = query_status(&service)?;
    Ok((service, status))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_service_set_start(name: *const u16, len: u32, start_mode: u32) -> i32 {
    guarded(|| {
        if !matches!(start_mode, SERVICE_AUTO_START | SERVICE_DEMAND_START) {
            return INVALID;
        }
        let Ok(name) = (unsafe { wide_argument(name, len, 256) }) else {
            return INVALID;
        };
        let service = match open_service(&name, SERVICE_CHANGE_CONFIG) {
            Ok(service) => service,
            Err(e) => return e,
        };
        if unsafe {
            ChangeServiceConfigW(
                service.0,
                SERVICE_NO_CHANGE,
                start_mode,
                SERVICE_NO_CHANGE,
                null(),
                null(),
                null_mut(),
                null(),
                null(),
                null(),
                null(),
            )
        } == 0
        {
            return last_error();
        }
        0
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_service_stop(name: *const u16, len: u32) -> i32 {
    guarded(|| {
        let Ok(name) = (unsafe { wide_argument(name, len, 256) }) else {
            return INVALID;
        };
        // ControlService itself can wait on the SCM. Don't give polling another
        // full timeout after the request returns.
        let deadline = Instant::now() + Duration::from_secs(30);
        let (service, status) = match service_status(&name, SERVICE_STOP) {
            Ok(info) => info,
            Err(e) if e == -(ERROR_SERVICE_NOT_ACTIVE as i32) => return 0,
            Err(e) => return e,
        };
        if status.dwCurrentState == SERVICE_STOPPED {
            return 0;
        }
        if status.dwCurrentState != SERVICE_STOP_PENDING {
            let mut result = SERVICE_STATUS::default();
            if unsafe { ControlService(service.0, SERVICE_CONTROL_STOP, &mut result) } == 0 {
                let error = unsafe { GetLastError() };
                return if error == ERROR_SERVICE_NOT_ACTIVE {
                    0
                } else {
                    failure(error)
                };
            }
        }
        loop {
            match query_status(&service) {
                Err(e) if e == -(ERROR_SERVICE_NOT_ACTIVE as i32) => return 0,
                Err(e) => return e,
                Ok(status) if status.dwCurrentState == SERVICE_STOPPED => return 0,
                _ => {}
            }
            let remaining = deadline.saturating_duration_since(Instant::now());
            if remaining.is_zero() {
                return -(ERROR_TIMEOUT as i32);
            }
            std::thread::sleep(remaining.min(Duration::from_millis(100)));
        }
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_service(name: *const u16, length: u32, output: *mut Service) -> i32 {
    guarded(|| {
        if output.is_null() || !output.is_aligned() {
            return INVALID;
        }
        let Ok(name) = (unsafe { wide_argument(name, length, 256) }) else {
            return INVALID;
        };
        unsafe {
            output.write(Service::default());
        }
        let (service, status) = match service_status(&name, SERVICE_QUERY_CONFIG) {
            Ok(info) => info,
            Err(e) if e == -(ERROR_SERVICE_DOES_NOT_EXIST as i32) => return 0,
            Err(e) => return e,
        };
        let mut needed = 0;
        if unsafe { QueryServiceConfigW(service.0, null_mut(), 0, &mut needed) } != 0 {
            return -31;
        }
        let error = unsafe { GetLastError() };
        if error != ERROR_INSUFFICIENT_BUFFER {
            return failure(error);
        }
        let mut start_mode = None;
        for _ in 0..3 {
            if needed == 0 || needed > 65536 {
                return INVALID;
            }
            let mut buffer = vec![0u64; (needed as usize).div_ceil(8)];
            let config = buffer.as_mut_ptr().cast::<QUERY_SERVICE_CONFIGW>();
            if unsafe { QueryServiceConfigW(service.0, config, needed, &mut needed) } != 0 {
                if buffer.len() * 8 < size_of::<QUERY_SERVICE_CONFIGW>() {
                    return -13;
                }
                start_mode = Some(unsafe { (*config).dwStartType });
                break;
            }
            let error = unsafe { GetLastError() };
            if error != ERROR_INSUFFICIENT_BUFFER {
                return failure(error);
            }
        }
        let Some(start_mode) = start_mode else {
            return -122;
        };
        let mut delay = SERVICE_DELAYED_AUTO_START_INFO::default();
        let delayed = unsafe {
            QueryServiceConfig2W(
                service.0,
                SERVICE_CONFIG_DELAYED_AUTO_START_INFO,
                (&mut delay as *mut SERVICE_DELAYED_AUTO_START_INFO).cast(),
                size_of::<SERVICE_DELAYED_AUTO_START_INFO>() as u32,
                &mut needed,
            )
        } != 0
            && delay.fDelayedAutostart != 0;
        unsafe {
            output.write(Service {
                exists: 1,
                running: (status.dwCurrentState == SERVICE_RUNNING) as u32,
                exit_code: status.dwWin32ExitCode,
                start_mode,
                delayed: delayed as u32,
            });
        }
        0
    })
}

#[repr(C)]
pub struct Adapter {
    name: [u16; 512],
    instance_id: [u16; 512],
    version: [u16; 128],
    date: [u16; 32],
    problem: u32,
}
impl Default for Adapter {
    fn default() -> Self {
        unsafe { std::mem::zeroed() }
    }
}
struct DeviceSet(HDEVINFO);
impl Drop for DeviceSet {
    fn drop(&mut self) {
        if self.0 != 0 && self.0 != -1 {
            unsafe {
                SetupDiDestroyDeviceInfoList(self.0);
            }
        }
    }
}

fn device_info() -> SP_DEVINFO_DATA {
    SP_DEVINFO_DATA {
        cbSize: size_of::<SP_DEVINFO_DATA>() as u32,
        ..Default::default()
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_device_change(instance_id: *const u16, len: u32, restart: u32) -> i32 {
    guarded(|| {
        if restart > 1 {
            return INVALID;
        }
        let Ok(id) = (unsafe { wide_argument(instance_id, len, 512) }) else {
            return INVALID;
        };
        if string(&id).trim().is_empty() {
            return INVALID;
        }
        let devices = DeviceSet(unsafe { SetupDiCreateDeviceInfoList(null(), null_mut()) });
        if devices.0 == 0 || devices.0 == -1 {
            return last_error();
        }
        let mut device = device_info();
        if unsafe { SetupDiOpenDeviceInfoW(devices.0, id.as_ptr(), null_mut(), 0, &mut device) }
            == 0
        {
            return last_error();
        }
        let change = SP_PROPCHANGE_PARAMS {
            ClassInstallHeader: SP_CLASSINSTALL_HEADER {
                cbSize: size_of::<SP_CLASSINSTALL_HEADER>() as u32,
                InstallFunction: DIF_PROPERTYCHANGE,
            },
            StateChange: if restart == 1 {
                DICS_PROPCHANGE
            } else {
                DICS_ENABLE
            },
            Scope: DICS_FLAG_GLOBAL,
            HwProfile: 0,
        };
        if unsafe {
            SetupDiSetClassInstallParamsW(
                devices.0,
                &device,
                &raw const change.ClassInstallHeader,
                size_of::<SP_PROPCHANGE_PARAMS>() as u32,
            )
        } == 0
            || unsafe { SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, devices.0, &device) } == 0
        {
            return last_error();
        }
        let mut params = SP_DEVINSTALL_PARAMS_W {
            cbSize: size_of::<SP_DEVINSTALL_PARAMS_W>() as u32,
            ..Default::default()
        };
        if unsafe { SetupDiGetDeviceInstallParamsW(devices.0, &device, &mut params) } == 0 {
            return last_error();
        }
        let mut status = 0;
        let mut problem = 0;
        let result = unsafe { CM_Get_DevNode_Status(&mut status, &mut problem, device.DevInst, 0) };
        if params.Flags & (DI_NEEDREBOOT | DI_NEEDRESTART) != 0
            || (result == CR_SUCCESS && status & DN_NEED_RESTART != 0)
        {
            return ERROR_SUCCESS_REBOOT_REQUIRED as i32;
        }
        if result != CR_SUCCESS {
            return failure(unsafe { CM_MapCrToWin32Err(result, ERROR_GEN_FAILURE) });
        }
        0
    })
}

struct Key(HKEY);
impl Drop for Key {
    fn drop(&mut self) {
        if !self.0.is_null() && self.0 != INVALID_HANDLE_VALUE {
            unsafe {
                RegCloseKey(self.0);
            }
        }
    }
}

fn device_property(set: HDEVINFO, device: &SP_DEVINFO_DATA, property: u32) -> String {
    let mut buffer = [0u16; 1024];
    if unsafe {
        SetupDiGetDeviceRegistryPropertyW(
            set,
            device,
            property,
            null_mut(),
            buffer.as_mut_ptr().cast(),
            size_of_val(&buffer) as u32,
            null_mut(),
        )
    } != 0
    {
        string(&buffer)
    } else {
        String::new()
    }
}
fn driver_string(set: HDEVINFO, device: &SP_DEVINFO_DATA, property: &DEVPROPKEY) -> String {
    let mut buffer = [0u16; 1024];
    let mut kind = 0;
    if unsafe {
        SetupDiGetDevicePropertyW(
            set,
            device,
            property,
            &mut kind,
            buffer.as_mut_ptr().cast(),
            size_of_val(&buffer) as u32,
            null_mut(),
            0,
        )
    } != 0
        && kind == DEVPROP_TYPE_STRING
    {
        string(&buffer)
    } else {
        String::new()
    }
}
pub(crate) fn format_driver_date(year: u16, month: u16, day: u16) -> String {
    fn decimal(out: &mut [u8], mut value: u16) {
        for digit in out.iter_mut().rev() {
            *digit = b'0' + (value % 10) as u8;
            value /= 10;
        }
    }

    // Treat dates too wide for YYYY-MM-DD as unavailable instead of truncating them.
    if year > 9999 || month > 99 || day > 99 {
        return String::new();
    }
    let mut text = [b'-'; 10];
    decimal(&mut text[..4], year);
    decimal(&mut text[5..7], month);
    decimal(&mut text[8..], day);
    String::from_utf8(text.to_vec()).unwrap_or_default()
}
fn driver_date(set: HDEVINFO, device: &SP_DEVINFO_DATA) -> String {
    let mut date = FILETIME::default();
    let mut kind = 0;
    let mut time = SYSTEMTIME::default();
    if unsafe {
        SetupDiGetDevicePropertyW(
            set,
            device,
            &DEVPKEY_Device_DriverDate,
            &mut kind,
            (&mut date as *mut FILETIME).cast(),
            size_of::<FILETIME>() as u32,
            null_mut(),
            0,
        )
    } != 0
        && kind == DEVPROP_TYPE_FILETIME
        && unsafe { FileTimeToSystemTime(&date, &mut time) } != 0
    {
        format_driver_date(time.wYear, time.wMonth, time.wDay)
    } else {
        String::new()
    }
}
// What a network device's driver key says: its interface id, interface type, medium and
// characteristics. Readable while the device is disabled or failed.
#[derive(Default)]
pub(crate) struct Driver {
    pub id: String,
    pub if_type: Option<u32>,
    pub medium: Option<u32>,
    pub characteristics: Option<u32>,
    pub service: String,
    pub matching_id: String,
    pub enumerator: String,
    pub name: String,
    pub description: String,
}
impl Driver {
    fn virtual_device(&self) -> bool {
        self.characteristics.is_some_and(|c| c & NCF_VIRTUAL != 0)
            || self.service.eq_ignore_ascii_case("vwifimp")
            || self.enumerator.eq_ignore_ascii_case("root")
            || self.enumerator.eq_ignore_ascii_case("swd")
    }

    fn display_name(&self) -> &str {
        if self.name.is_empty() {
            &self.description
        } else {
            &self.name
        }
    }
}
fn driver(set: HDEVINFO, device: &SP_DEVINFO_DATA) -> Driver {
    let properties = Driver {
        service: driver_string(set, device, &DEVPKEY_Device_Service),
        matching_id: driver_string(set, device, &DEVPKEY_Device_MatchingDeviceId),
        enumerator: device_property(set, device, SPDRP_ENUMERATOR_NAME),
        name: device_property(set, device, SPDRP_FRIENDLYNAME),
        description: device_property(set, device, SPDRP_DEVICEDESC),
        ..Default::default()
    };
    let key =
        Key(unsafe { SetupDiOpenDevRegKey(set, device, DICS_FLAG_GLOBAL, 0, DIREG_DRV, KEY_READ) });
    if key.0 == INVALID_HANDLE_VALUE {
        return properties;
    }
    let mut data = [0u16; 128];
    let mut bytes = size_of_val(&data) as u32;
    let id = if unsafe {
        RegGetValueW(
            key.0,
            null(),
            wide("NetCfgInstanceId").as_ptr(),
            RRF_RT_REG_SZ,
            null_mut(),
            data.as_mut_ptr().cast(),
            &mut bytes,
        )
    } == 0
    {
        string(&data).trim_matches(['{', '}']).to_ascii_lowercase()
    } else {
        String::new()
    };
    let number = |name: &str| {
        let mut value = [0u16; 32];
        let mut bytes = size_of_val(&value) as u32;
        let mut kind = 0;
        if unsafe {
            RegGetValueW(
                key.0,
                null(),
                wide(name).as_ptr(),
                RRF_RT_REG_DWORD | RRF_RT_REG_SZ,
                &mut kind,
                value.as_mut_ptr().cast(),
                &mut bytes,
            )
        } != 0
        {
            return None;
        }
        if kind == REG_DWORD && bytes == 4 {
            return Some(u32::from(value[0]) | (u32::from(value[1]) << 16));
        }
        let text = string(&value);
        match text.strip_prefix("0x").or_else(|| text.strip_prefix("0X")) {
            Some(hex) => u32::from_str_radix(hex, 16).ok(),
            None => text.parse().ok(),
        }
    };
    Driver {
        id,
        if_type: number("*IfType"),
        medium: number("*PhysicalMediaType"),
        characteristics: number("Characteristics"),
        ..properties
    }
}

fn network_devices(mut visit: impl FnMut(HDEVINFO, &SP_DEVINFO_DATA, Driver)) -> Result<(), i32> {
    let devices = DeviceSet(unsafe {
        SetupDiGetClassDevsW(&GUID_DEVCLASS_NET, null(), null_mut(), DIGCF_PRESENT)
    });
    if devices.0 == 0 || devices.0 == -1 {
        return Err(last_error());
    }
    for index in 0..4096 {
        let mut device = device_info();
        if unsafe { SetupDiEnumDeviceInfo(devices.0, index, &mut device) } == 0 {
            let error = unsafe { GetLastError() };
            return if error == ERROR_NO_MORE_ITEMS {
                Ok(())
            } else {
                Err(failure(error))
            };
        }
        visit(devices.0, &device, driver(devices.0, &device));
    }
    Err(-122)
}
const NCF_VIRTUAL: u32 = 0x1;
const NCF_PHYSICAL: u32 = 0x4;
// Consult names only when the driver supplied no type or medium.
pub(crate) fn is_wifi(driver: &Driver, listed: bool) -> bool {
    if driver.virtual_device() || driver.service.eq_ignore_ascii_case("bthpan") {
        return false;
    }
    if driver.if_type.is_none() && driver.medium.is_none() {
        return listed || wifi_name(driver.display_name());
    }
    (driver.if_type == Some(IF_TYPE_IEEE80211) || matches!(driver.medium, Some(1 | 9)))
        && driver.characteristics.is_none_or(|c| c & NCF_PHYSICAL != 0)
}

pub(crate) fn rank(problem: u32, listed: bool, connected: bool) -> u8 {
    u8::from(problem == 0) * 4 + u8::from(connected) * 2 + u8::from(listed)
}
pub(crate) fn virtual_rank(problem: u32) -> u8 {
    u8::from(problem != 0)
}
fn wifi_name(name: &str) -> bool {
    let name = name.to_ascii_lowercase();
    !["virtual", "bluetooth", "wi-fi direct"]
        .iter()
        .any(|p| name.contains(p))
        && ["wi-fi", "wifi", "wireless", "wlan", "802.11"]
            .iter()
            .any(|p| name.contains(p))
}

fn connected_wifi() -> Vec<String> {
    let Some(handle) = WlanHandle::open() else {
        return Vec::new();
    };
    let mut list = null_mut();
    if unsafe { WlanEnumInterfaces(handle.0, null(), &mut list) } != 0 || list.is_null() {
        return Vec::new();
    }
    let _memory = WlanMemory(list.cast());
    if !list.is_aligned() {
        return Vec::new();
    }
    let Ok(rows) =
        (unsafe { table_rows(&raw const (*list).InterfaceInfo, (*list).dwNumberOfItems) })
    else {
        return Vec::new();
    };
    rows.iter()
        .filter(|r| r.isState == wlan_interface_state_connected)
        .map(|r| guid_text(&r.InterfaceGuid))
        .collect()
}

unsafe fn wifi_adapter(output: *mut Adapter, virtual_only: bool) -> i32 {
    if output.is_null() || !output.is_aligned() {
        return INVALID;
    }
    unsafe { output.write(Adapter::default()) };
    let mut wireless = Vec::new();
    let mut connected = Vec::new();
    if !virtual_only {
        connected = connected_wifi();
        if let Ok(table) = interfaces() {
            wireless.extend(
                table
                    .rows()
                    .unwrap_or_default()
                    .iter()
                    .filter(|r| {
                        r.InterfaceAndOperStatusFlags._bitfield & 3 == 1
                            && (r.Type == IF_TYPE_IEEE80211
                                || matches!(r.PhysicalMediumType, 1 | 9))
                    })
                    .map(|r| guid_text(&r.InterfaceGuid)),
            );
        }
    }
    let mut selected = Adapter::default();
    let mut best = None;
    let result = network_devices(|set, device, driver| {
        let active = connected.contains(&driver.id);
        let listed = active || wireless.contains(&driver.id);
        if virtual_only {
            if !driver.service.eq_ignore_ascii_case("vwifimp") {
                return;
            }
        } else if !is_wifi(&driver, listed) {
            return;
        }
        let mut status = 0;
        let mut problem = 0;
        if unsafe { CM_Get_DevNode_Status(&mut status, &mut problem, device.DevInst, 0) }
            != CR_SUCCESS
        {
            return;
        }
        if status & DN_HAS_PROBLEM == 0 {
            problem = 0;
        }
        let score = if virtual_only {
            virtual_rank(problem)
        } else {
            rank(problem, listed, active)
        };
        if best.is_some_and(|b| score <= b) {
            return;
        }
        let mut candidate = Adapter::default();
        if unsafe {
            SetupDiGetDeviceInstanceIdW(
                set,
                device,
                candidate.instance_id.as_mut_ptr(),
                candidate.instance_id.len() as u32,
                null_mut(),
            )
        } == 0
        {
            return;
        }
        copy_text(&mut candidate.name, driver.display_name());
        copy_text(
            &mut candidate.version,
            &driver_string(set, device, &DEVPKEY_Device_DriverVersion),
        );
        copy_text(&mut candidate.date, &driver_date(set, device));
        candidate.problem = problem;
        selected = candidate;
        best = Some(score);
    });
    if let Err(e) = result {
        return e;
    }
    unsafe { output.write(selected) };
    0
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_wifi_adapter(output: *mut Adapter) -> i32 {
    guarded(|| unsafe { wifi_adapter(output, false) })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_virtual_wifi_adapter(output: *mut Adapter) -> i32 {
    guarded(|| unsafe { wifi_adapter(output, true) })
}

// IP Helper tables have a count followed by typed rows. A u64 allocation
// gives them proper alignment; retry if the table grows between size and read calls.
fn ip_table(mut read: impl FnMut(*mut std::ffi::c_void, *mut u32) -> u32) -> Result<Vec<u64>, i32> {
    let mut size = 0;
    let error = read(null_mut(), &mut size);
    if error == 0 {
        return Ok(Vec::new());
    }
    if error != ERROR_INSUFFICIENT_BUFFER {
        return Err(failure(error));
    }
    for attempt in 0..3 {
        if size == 0 || size > 16 * 1024 * 1024 {
            return Err(INVALID);
        }
        let alloc = if attempt == 0 {
            size
        } else {
            size.saturating_add(1024).min(16 * 1024 * 1024)
        };
        let mut data = vec![0u64; (alloc as usize).div_ceil(8)];
        let mut capacity = (data.len() * 8) as u32;
        let error = read(data.as_mut_ptr().cast(), &mut capacity);
        if error == 0 {
            return Ok(data);
        }
        if error != ERROR_INSUFFICIENT_BUFFER {
            return Err(failure(error));
        }
        size = capacity;
    }
    Err(-122)
}

// Mobile Hotspot can leave both HomeNet sharing flags unset. Check that the
// SharedAccess process actually serves DHCP on this exact IPv4 address.
fn serves_dhcp(row: &MIB_UDPROW_OWNER_PID, pid: u32, gateway: u32) -> bool {
    pid != 0
        && row.dwOwningPid == pid
        && gateway != 0
        && row.dwLocalAddr == gateway
        && u16::from_be(row.dwLocalPort as u16) == 67
}

#[unsafe(no_mangle)]
pub extern "C" fn oh_ics_dhcp(gateway: u32) -> i32 {
    guarded(|| {
        let (_service, status) = match service_status(&wide("SharedAccess"), 0) {
            Ok(info) => info,
            Err(e) => return e,
        };
        if status.dwCurrentState != SERVICE_RUNNING {
            return 0;
        }
        let data = match ip_table(|p, n| unsafe {
            GetExtendedUdpTable(
                p,
                n,
                0,
                windows_sys::Win32::Networking::WinSock::AF_INET.into(),
                UDP_TABLE_OWNER_PID,
                0,
            )
        }) {
            Ok(data) => data,
            Err(e) if e == -(ERROR_NO_DATA as i32) => return 0,
            Err(e) => return e,
        };
        if data.len() * 8 < size_of::<MIB_UDPTABLE_OWNER_PID>() {
            return 0;
        }
        let table = data.as_ptr().cast::<MIB_UDPTABLE_OWNER_PID>();
        let count = unsafe { (*table).dwNumEntries as usize };
        let offset = offset_of!(MIB_UDPTABLE_OWNER_PID, table);
        if count > (data.len() * 8 - offset) / size_of::<MIB_UDPROW_OWNER_PID>() {
            return -13;
        }
        let rows = unsafe { slice::from_raw_parts(data.as_ptr().byte_add(offset).cast(), count) };
        rows.iter()
            .any(|row| serves_dhcp(row, status.dwProcessId, gateway)) as i32
    })
}

#[test]
fn dhcp_must_match_the_service_address_and_port() {
    let addr = u32::from_ne_bytes([192, 168, 137, 1]);
    let mut row = MIB_UDPROW_OWNER_PID {
        dwLocalAddr: addr,
        dwLocalPort: 67u16.to_be().into(),
        dwOwningPid: 123,
    };
    assert!(serves_dhcp(&row, 123, addr));
    assert!(!serves_dhcp(&row, 456, addr));
    assert!(!serves_dhcp(&row, 123, addr + 1));
    row.dwLocalPort = 68u16.to_be().into();
    assert!(!serves_dhcp(&row, 123, addr));
    row.dwLocalPort = 67u16.to_be().into();
    row.dwLocalAddr = 0;
    assert!(!serves_dhcp(&row, 123, addr));
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct Neighbor {
    mac: u64,
    address: u32,
    reserved: u32,
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_neighbors(
    gateway: *const u8,
    len: u32,
    output: *mut Neighbor,
    capacity: u32,
) -> i32 {
    guarded(|| {
        if output.is_null() || !output.is_aligned() || capacity > 4096 {
            return INVALID;
        }
        let Ok(gateway) = (unsafe { ipv4_input(gateway, len) }) else {
            return INVALID;
        };
        let gateway = u32::from_ne_bytes(gateway.octets());
        let addresses = match ip_table(|p, n| unsafe { GetIpAddrTable(p.cast(), n, 0) }) {
            Ok(t) => t,
            Err(e) if e == -(ERROR_NO_DATA as i32) => return 0,
            Err(e) => return e,
        };
        let addr_offset = offset_of!(MIB_IPADDRTABLE, table);
        if addresses.len() * 8 < addr_offset {
            return 0;
        }
        let table = addresses.as_ptr().cast::<MIB_IPADDRTABLE>();
        let count = unsafe { (*table).dwNumEntries as usize };
        if count > (addresses.len() * 8 - addr_offset) / size_of::<MIB_IPADDRROW_XP>() {
            return -13;
        }
        let rows: &[MIB_IPADDRROW_XP] = unsafe {
            slice::from_raw_parts(addresses.as_ptr().byte_add(addr_offset).cast(), count)
        };
        let Some(index) = rows.iter().find(|r| r.dwAddr == gateway).map(|r| r.dwIndex) else {
            return 0;
        };
        let neighbors = match MibTable::read(|p| unsafe { GetIpNetTable2(AF_INET, p) }) {
            Ok(t) => t,
            Err(e) if e == -(ERROR_NO_DATA as i32) => return 0,
            Err(e) => return e,
        };
        let rows =
            match unsafe { table_rows(&raw const (*neighbors.0).Table, (*neighbors.0).NumEntries) }
            {
                Ok(rows) => rows,
                Err(e) => return e,
            };
        let selected = best_neighbors(rows, index, gateway);
        if selected.len() > capacity as usize {
            return -122;
        }
        let count = selected.len();
        for (i, (mac, (_, address))) in selected.into_iter().enumerate() {
            unsafe {
                output.add(i).write(Neighbor {
                    mac,
                    address,
                    reserved: 0,
                })
            };
        }
        count as i32
    })
}

pub(crate) fn neighbor_priority(in_ics_subnet: bool, state: i32) -> u8 {
    let score = if state == NlnsReachable {
        4
    } else if state == NlnsDelay || state == NlnsProbe {
        3
    } else if state == NlnsStale {
        2
    } else if state == NlnsPermanent {
        1
    } else {
        return 0;
    };
    u8::from(in_ics_subnet) * 4 + score
}

pub(crate) fn best_neighbors(
    rows: &[MIB_IPNET_ROW2],
    index: u32,
    gateway: u32,
) -> HashMap<u64, (u8, u32)> {
    let mut selected = HashMap::new();
    for row in rows {
        if row.InterfaceIndex != index
            || row.PhysicalAddressLength != 6
            || unsafe { row.Address.si_family } != AF_INET
        {
            continue;
        }
        let address = unsafe { row.Address.Ipv4.sin_addr.S_un.S_addr };
        let same_subnet = (address ^ gateway) & u32::from_be(0xffffff00) == 0;
        let score = neighbor_priority(same_subnet, row.State);
        if score == 0 || address == gateway {
            continue;
        }
        let mut mac = [0u8; 8];
        mac[..6].copy_from_slice(&row.PhysicalAddress[..6]);
        let entry = selected.entry(u64::from_le_bytes(mac)).or_insert((0, 0));
        if score > entry.0 {
            *entry = (score, address);
        }
    }
    selected
}

struct WlanHandle(HANDLE);
impl Drop for WlanHandle {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe {
                WlanCloseHandle(self.0, null());
            }
        }
    }
}
struct WlanMemory(*mut std::ffi::c_void);
impl Drop for WlanMemory {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe {
                WlanFreeMemory(self.0);
            }
        }
    }
}

impl WlanHandle {
    fn open() -> Option<Self> {
        let mut handle = null_mut();
        let mut version = 0;
        if unsafe { WlanOpenHandle(2, null(), &mut version, &mut handle) } != 0 || handle.is_null()
        {
            return None;
        }
        Some(Self(handle))
    }

    fn query<T>(&self, id: &GUID, opcode: WLAN_INTF_OPCODE) -> Result<WlanMemory, u32> {
        let mut data = null_mut();
        let mut bytes = 0;
        let error = unsafe {
            WlanQueryInterface(
                self.0,
                id,
                opcode,
                null(),
                &mut bytes,
                &mut data,
                null_mut(),
            )
        };
        if error != 0 {
            return Err(error);
        }
        let memory = WlanMemory(data);
        if data.is_null() || !data.cast::<T>().is_aligned() || (bytes as usize) < size_of::<T>() {
            return Err(ERROR_INVALID_DATA);
        }
        Ok(memory)
    }

    fn channel_frequency(&self, id: &GUID, phy_type: u32, denied: bool) -> i32 {
        if let Ok(memory) = self.query::<u32>(id, wlan_intf_opcode_channel_number) {
            let channel = unsafe { *memory.0.cast::<u32>() };
            let khz = channel_frequency_khz(channel, phy_type);
            if khz > 0 {
                return khz;
            }
        }
        if denied {
            -(ERROR_ACCESS_DENIED as i32)
        } else {
            0
        }
    }
}

pub(crate) fn channel_frequency_khz(channel: u32, phy_type: u32) -> i32 {
    // HE/EHT alone does not identify the band on overlapping channel numbers.
    let mhz = match channel {
        1..=13 => 2407 + channel * 5,
        14 => 2484,
        36..=177 => 5000 + channel * 5,
        17..=33 | 181..=233 if channel % 4 == 1 && (10..=12).contains(&phy_type) => {
            5950 + channel * 5
        }
        _ => return 0,
    };
    (mhz * 1000) as i32
}

fn bss_frequency(
    handle: &WlanHandle,
    id: &GUID,
    info: &WLAN_CONNECTION_ATTRIBUTES,
) -> Result<i32, u32> {
    let association = &info.wlanAssociationAttributes;
    let mut networks = null_mut();
    let error = unsafe {
        WlanGetNetworkBssList(
            handle.0,
            id,
            &association.dot11Ssid,
            association.dot11BssType,
            info.wlanSecurityAttributes.bSecurityEnabled,
            null(),
            &mut networks,
        )
    };
    if error != 0 {
        return Err(error);
    }
    let memory = WlanMemory(networks.cast());
    if memory.0.is_null() || !networks.is_aligned() {
        return Ok(0);
    }
    let count = unsafe { (*networks).dwNumberOfItems as usize };
    let size = unsafe { (*networks).dwTotalSize as usize };
    if count
        .checked_mul(size_of::<WLAN_BSS_ENTRY>())
        .and_then(|n| n.checked_add(offset_of!(WLAN_BSS_LIST, wlanBssEntries)))
        .is_none_or(|total| total > size)
    {
        return Ok(0);
    }
    let entries = unsafe { table_rows(&raw const (*networks).wlanBssEntries, count as u32) }
        .map_err(|_| ERROR_INVALID_DATA)?;
    Ok(entries
        .iter()
        .find(|e| e.dot11Bssid == association.dot11Bssid)
        .map(|e| e.ulChCenterFrequency as i32)
        .unwrap_or(0))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_wlan_frequency(id: *const GUID) -> i32 {
    guarded(|| {
        if id.is_null() || !id.is_aligned() {
            return INVALID;
        }
        let id = unsafe { &*id };
        let Some(handle) = WlanHandle::open() else {
            return 0;
        };
        let connection = match handle
            .query::<WLAN_CONNECTION_ATTRIBUTES>(id, wlan_intf_opcode_current_connection)
        {
            Ok(memory) => memory,
            Err(ERROR_ACCESS_DENIED) => {
                // Location restrictions can also block the association query itself.
                if let Ok(state) =
                    handle.query::<WLAN_INTERFACE_STATE>(id, wlan_intf_opcode_interface_state)
                    && unsafe { *state.0.cast::<WLAN_INTERFACE_STATE>() }
                        != wlan_interface_state_connected
                {
                    return 0;
                }
                return handle.channel_frequency(id, 0, true);
            }
            Err(_) => return 0,
        };
        let info = unsafe { &*connection.0.cast::<WLAN_CONNECTION_ATTRIBUTES>() };
        if info.isState != wlan_interface_state_connected {
            return 0;
        }
        match bss_frequency(&handle, id, info) {
            Ok(khz) if khz > 0 => khz,
            bss => handle.channel_frequency(
                id,
                info.wlanAssociationAttributes.dot11PhyType as u32,
                bss == Err(ERROR_ACCESS_DENIED),
            ),
        }
    })
}
