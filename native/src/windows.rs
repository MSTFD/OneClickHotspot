// Typed Windows SDK bindings; the host does not parse native memory layouts.
use crate::{INVALID, guarded, input};
use std::{
    mem::{offset_of, size_of},
    ptr::{null, null_mut},
    slice,
};
use windows_sys::Win32::{
    Devices::{DeviceAndDriverInstallation::*, Properties::*},
    Foundation::*,
    NetworkManagement::{IpHelper::*, WiFi::*},
    System::{Registry::*, Services::*, Time::*},
};
use windows_sys::core::GUID;

fn last_error() -> i32 {
    -(unsafe { GetLastError() }.max(1) as i32)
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
fn guid_text(g: &GUID) -> String {
    format!(
        "{:08x}-{:04x}-{:04x}-{:02x}{:02x}-{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}",
        g.data1,
        g.data2,
        g.data3,
        g.data4[0],
        g.data4[1],
        g.data4[2],
        g.data4[3],
        g.data4[4],
        g.data4[5],
        g.data4[6],
        g.data4[7]
    )
}

struct IfTable(*mut MIB_IF_TABLE2);
impl Drop for IfTable {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe {
                FreeMibTable(self.0.cast());
            }
        }
    }
}
fn interfaces() -> Result<IfTable, i32> {
    let mut table = null_mut();
    let error = unsafe { GetIfTable2(&mut table) };
    if error != 0 {
        Err(-(error as i32))
    } else if table.is_null() {
        Err(-31)
    } else {
        Ok(IfTable(table))
    }
}
impl IfTable {
    fn rows(&self) -> &[MIB_IF_ROW2] {
        unsafe { slice::from_raw_parts((*self.0).Table.as_ptr(), (*self.0).NumEntries as usize) }
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_hardware_guids(output: *mut GUID, capacity: u32) -> i32 {
    guarded(|| {
        if output.is_null() || !output.is_aligned() || capacity > 4096 {
            return INVALID;
        }
        let table = match interfaces() {
            Ok(t) => t,
            Err(e) => return e,
        };
        let rows: Vec<_> = table
            .rows()
            .iter()
            .filter(|r| r.InterfaceAndOperStatusFlags._bitfield & 3 == 1)
            .collect();
        if rows.len() > capacity as usize {
            return -122;
        }
        for (i, row) in rows.iter().enumerate() {
            unsafe {
                output.add(i).write(row.InterfaceGuid);
            }
        }
        rows.len() as i32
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

fn service_status(
    name: &[u16],
    access: u32,
) -> Result<(ServiceHandle, SERVICE_STATUS_PROCESS), i32> {
    if name.last() != Some(&0) {
        return Err(INVALID);
    }
    let manager = ServiceHandle(unsafe { OpenSCManagerW(null(), null(), SC_MANAGER_CONNECT) });
    if manager.0.is_null() {
        return Err(last_error());
    }
    let service = ServiceHandle(unsafe {
        OpenServiceW(manager.0, name.as_ptr(), SERVICE_QUERY_STATUS | access)
    });
    if service.0.is_null() {
        return Err(last_error());
    }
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
    Ok((service, status))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_service(name: *const u16, length: u32, output: *mut Service) -> i32 {
    guarded(|| {
        if output.is_null()
            || !output.is_aligned()
            || name.is_null()
            || !name.is_aligned()
            || length == 0
            || length > 256
        {
            return INVALID;
        }
        let name = unsafe { slice::from_raw_parts(name, length as usize) };
        if name.contains(&0) {
            return INVALID;
        }
        let name: Vec<_> = name.iter().copied().chain(Some(0)).collect();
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
            return -(error.max(1) as i32);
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
                return -(error.max(1) as i32);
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

fn device_name(set: HDEVINFO, device: &SP_DEVINFO_DATA) -> String {
    for property in [SPDRP_FRIENDLYNAME, SPDRP_DEVICEDESC] {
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
            return string(&buffer);
        }
    }
    String::new()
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
        format!("{:04}-{:02}-{:02}", time.wYear, time.wMonth, time.wDay)
    } else {
        String::new()
    }
}
// What a network device's driver key says: its interface id, interface type, medium and
// characteristics. Readable while the device is disabled or failed.
#[derive(Default)]
struct Driver {
    id: String,
    if_type: Option<u32>,
    medium: Option<u32>,
    characteristics: Option<u32>,
}
fn driver(set: HDEVINFO, device: &SP_DEVINFO_DATA) -> Driver {
    let key =
        Key(unsafe { SetupDiOpenDevRegKey(set, device, DICS_FLAG_GLOBAL, 0, DIREG_DRV, KEY_READ) });
    if key.0 == INVALID_HANDLE_VALUE {
        return Driver::default();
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
    let dword = |name: &str| {
        let mut value = 0u32;
        let mut bytes = size_of::<u32>() as u32;
        (unsafe {
            RegGetValueW(
                key.0,
                null(),
                wide(name).as_ptr(),
                RRF_RT_REG_DWORD,
                null_mut(),
                (&raw mut value).cast(),
                &mut bytes,
            )
        } == 0)
            .then_some(value)
    };
    Driver {
        id,
        if_type: dword("*IfType"),
        medium: dword("*PhysicalMediaType"),
        characteristics: dword("Characteristics"),
    }
}
const NCF_VIRTUAL: u32 = 0x1;
const NCF_PHYSICAL: u32 = 0x4;
// Wi-Fi by its driver's word: interface type 71 or the 802.11 medium, on a physical
// device, which leaves out Wi-Fi Direct's virtual adapters and cellular modems. A driver
// that doesn't say is judged by a Wi-Fi interface Windows lists for it, or else by name.
pub(crate) fn is_wifi(
    if_type: Option<u32>,
    medium: Option<u32>,
    characteristics: Option<u32>,
    listed: bool,
    name: &str,
) -> bool {
    if if_type.is_none() && medium.is_none() {
        return listed || wifi_name(name);
    }
    (if_type == Some(71) || medium == Some(9))
        && characteristics.is_none_or(|c| c & NCF_PHYSICAL != 0 && c & NCF_VIRTUAL == 0)
}
// Of several Wi-Fi adapters, a working one first, then one with a Wi-Fi interface up.
pub(crate) fn rank(problem: u32, listed: bool) -> u8 {
    u8::from(problem == 0) * 2 + u8::from(listed)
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

#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_wifi_adapter(output: *mut Adapter) -> i32 {
    guarded(|| {
        if output.is_null() || !output.is_aligned() {
            return INVALID;
        }
        unsafe {
            output.write(Adapter::default());
        }
        let wireless: Vec<String> = interfaces()
            .map(|t| {
                t.rows()
                    .iter()
                    .filter(|r| {
                        r.InterfaceAndOperStatusFlags._bitfield & 3 == 1
                            && (r.Type == 71 || r.PhysicalMediumType == 9)
                    })
                    .map(|r| guid_text(&r.InterfaceGuid))
                    .collect()
            })
            .unwrap_or_default();
        let devices = DeviceSet(unsafe {
            SetupDiGetClassDevsW(&GUID_DEVCLASS_NET, null(), null_mut(), DIGCF_PRESENT)
        });
        if devices.0 == 0 || devices.0 == -1 {
            return last_error();
        }
        let mut selected = Adapter::default();
        let mut selected_rank = 0;
        let mut found = false;
        for index in 0..4096 {
            let mut device = SP_DEVINFO_DATA {
                cbSize: size_of::<SP_DEVINFO_DATA>() as u32,
                ..Default::default()
            };
            if unsafe { SetupDiEnumDeviceInfo(devices.0, index, &mut device) } == 0 {
                if unsafe { GetLastError() } != ERROR_NO_MORE_ITEMS {
                    return last_error();
                }
                break;
            }
            let name = device_name(devices.0, &device);
            let driver = driver(devices.0, &device);
            let listed = wireless.contains(&driver.id);
            if !is_wifi(
                driver.if_type,
                driver.medium,
                driver.characteristics,
                listed,
                &name,
            ) {
                continue;
            }
            let mut status = 0;
            let mut problem = 0;
            if unsafe { CM_Get_DevNode_Status(&mut status, &mut problem, device.DevInst, 0) }
                != CR_SUCCESS
            {
                continue;
            }
            if status & DN_HAS_PROBLEM == 0 {
                problem = 0;
            }
            if found && rank(problem, listed) <= selected_rank {
                continue;
            }
            let mut candidate = Adapter::default();
            if unsafe {
                SetupDiGetDeviceInstanceIdW(
                    devices.0,
                    &device,
                    candidate.instance_id.as_mut_ptr(),
                    candidate.instance_id.len() as u32,
                    null_mut(),
                )
            } == 0
            {
                continue;
            }
            copy_text(&mut candidate.name, &name);
            copy_text(
                &mut candidate.version,
                &driver_string(devices.0, &device, &DEVPKEY_Device_DriverVersion),
            );
            copy_text(&mut candidate.date, &driver_date(devices.0, &device));
            candidate.problem = problem;
            selected = candidate;
            selected_rank = rank(problem, listed);
            found = true;
        }
        unsafe {
            output.write(selected);
        }
        0
    })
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
        return Err(-(error as i32));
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
            return Err(-(error as i32));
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
        let Ok(gateway) = (unsafe { input(gateway, len, 64) }) else {
            return INVALID;
        };
        let Ok(gateway) = std::str::from_utf8(gateway) else {
            return INVALID;
        };
        let Ok(gateway) = gateway.parse::<std::net::Ipv4Addr>() else {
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
        let neighbors = match ip_table(|p, n| unsafe { GetIpNetTable(p.cast(), n, 0) }) {
            Ok(t) => t,
            Err(e) if e == -(ERROR_NO_DATA as i32) => return 0,
            Err(e) => return e,
        };
        let net_offset = offset_of!(MIB_IPNETTABLE, table);
        if neighbors.len() * 8 < net_offset {
            return 0;
        }
        let table = neighbors.as_ptr().cast::<MIB_IPNETTABLE>();
        let count = unsafe { (*table).dwNumEntries as usize };
        if count > (neighbors.len() * 8 - net_offset) / size_of::<MIB_IPNETROW_LH>() {
            return -13;
        }
        let rows: &[MIB_IPNETROW_LH] =
            unsafe { slice::from_raw_parts(neighbors.as_ptr().byte_add(net_offset).cast(), count) };
        let selected: Vec<_> = rows
            .iter()
            .filter(|r| {
                r.dwIndex == index
                    && r.dwPhysAddrLen == 6
                    && unsafe { r.Anonymous.dwType } >= 3
                    && r.dwAddr != gateway
            })
            .collect();
        if selected.len() > capacity as usize {
            return -122;
        }
        for (i, row) in selected.iter().enumerate() {
            let mut mac = [0u8; 8];
            mac[..6].copy_from_slice(&row.bPhysAddr[..6]);
            unsafe {
                output.add(i).write(Neighbor {
                    mac: u64::from_le_bytes(mac),
                    address: row.dwAddr,
                    reserved: 0,
                });
            }
        }
        selected.len() as i32
    })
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

#[unsafe(no_mangle)]
pub unsafe extern "C" fn oh_wlan_frequency(id: *const GUID) -> i32 {
    guarded(|| {
        if id.is_null() || !id.is_aligned() {
            return INVALID;
        }
        let mut handle = null_mut();
        let mut bytes = 0;
        if unsafe { WlanOpenHandle(2, null(), &mut bytes, &mut handle) } != 0 {
            return 0;
        }
        let handle = WlanHandle(handle);
        if handle.0.is_null() {
            return 0;
        }
        let mut connection = null_mut();
        if unsafe {
            WlanQueryInterface(
                handle.0,
                id,
                wlan_intf_opcode_current_connection,
                null(),
                &mut bytes,
                &mut connection,
                null_mut(),
            )
        } != 0
        {
            return 0;
        }
        let connection = WlanMemory(connection);
        if connection.0.is_null() || (bytes as usize) < size_of::<WLAN_CONNECTION_ATTRIBUTES>() {
            return 0;
        }
        let info = unsafe { &*connection.0.cast::<WLAN_CONNECTION_ATTRIBUTES>() };
        if info.isState != wlan_interface_state_connected {
            return 0;
        }
        let mut networks = null_mut();
        if unsafe {
            WlanGetNetworkBssList(
                handle.0,
                id,
                null(),
                dot11_BSS_type_any,
                0,
                null(),
                &mut networks,
            )
        } != 0
        {
            return 0;
        }
        let memory = WlanMemory(networks.cast());
        if memory.0.is_null() {
            return 0;
        }
        let list = unsafe { &*memory.0.cast::<WLAN_BSS_LIST>() };
        let count = list.dwNumberOfItems as usize;
        if count
            .checked_mul(size_of::<WLAN_BSS_ENTRY>())
            .and_then(|n| n.checked_add(offset_of!(WLAN_BSS_LIST, wlanBssEntries)))
            .is_none_or(|total| total > list.dwTotalSize as usize)
        {
            return 0;
        }
        let entries = unsafe { slice::from_raw_parts(list.wlanBssEntries.as_ptr(), count) };
        entries
            .iter()
            .find(|e| e.dot11Bssid == info.wlanAssociationAttributes.dot11Bssid)
            .map(|e| e.ulChCenterFrequency as i32)
            .unwrap_or(0)
    })
}
