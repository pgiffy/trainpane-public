using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Security.Cryptography;
using uniffi.trainpane;

namespace Trainpane;

static class BleUuid
{
    /// <summary>A Bluetooth SIG 16-bit UUID on the SIG base UUID.</summary>
    public static Guid Short(ushort value) => new($"0000{value:X4}-0000-1000-8000-00805F9B34FB");

    public static readonly Guid TreadmillService = Short(0x1826);
    public static readonly Guid TreadmillData = Short(0x2ACD);
    public static readonly Guid IndoorBikeData = Short(0x2AD2);
    public static readonly Guid RunningService = Short(0x1814);
    public static readonly Guid RunningMeasurement = Short(0x2A53);
    public static readonly Guid CyclingPowerService = Short(0x1818);
    public static readonly Guid CyclingPowerMeasurement = Short(0x2A63);
    public static readonly Guid CyclingSpeedService = Short(0x1816);
    public static readonly Guid CyclingSpeedMeasurement = Short(0x2A5B);
    public static readonly Guid HeartRateService = Short(0x180D);
    public static readonly Guid HeartRateMeasurement = Short(0x2A37);
    public static readonly Guid FitnessMachineControlPoint = Short(0x2AD9);
    /// <summary>Zwift Ride handlebar controls. The Ride advertises FC82; older controllers the long custom service.</summary>
    public static readonly Guid ZwiftRideService = Short(0xFC82);
    public static readonly Guid ZwiftService = new("00000001-19CA-4651-86E5-FA29DCDD09D1");
    public static readonly Guid ZwiftAsync = new("00000002-19CA-4651-86E5-FA29DCDD09D1");
    public static readonly Guid ZwiftSyncRx = new("00000003-19CA-4651-86E5-FA29DCDD09D1");
    public static readonly Guid ZwiftSyncTx = new("00000004-19CA-4651-86E5-FA29DCDD09D1");
    /// <summary>Device Information: who made the device and what firmware it runs, for equipment reports and the log. The serial number (2A25) is left alone.</summary>
    public static readonly Guid DeviceInformation = Short(0x180A);
    public static readonly Dictionary<Guid, DeviceInfoField> DeviceInfoFields = new()
    {
        [Short(0x2A29)] = DeviceInfoField.Manufacturer,
        [Short(0x2A24)] = DeviceInfoField.Model,
        [Short(0x2A26)] = DeviceInfoField.Firmware,
        [Short(0x2A27)] = DeviceInfoField.Hardware,
        [Short(0x2A28)] = DeviceInfoField.Software,
    };

    /// <summary>Which characteristics each service is read for.</summary>
    public static readonly Dictionary<Guid, Guid[]> Wanted = new()
    {
        // The Fitness Machine Service: treadmills send Treadmill Data, trainers and spin
        // bikes Indoor Bike Data.
        [TreadmillService] = new[] { TreadmillData, IndoorBikeData, FitnessMachineControlPoint },
        [RunningService] = new[] { RunningMeasurement },
        [CyclingPowerService] = new[] { CyclingPowerMeasurement },
        [CyclingSpeedService] = new[] { CyclingSpeedMeasurement },
        [HeartRateService] = new[] { HeartRateMeasurement },
        [ZwiftRideService] = new[] { ZwiftAsync, ZwiftSyncRx, ZwiftSyncTx },
        [ZwiftService] = new[] { ZwiftAsync, ZwiftSyncRx, ZwiftSyncTx },
        [DeviceInformation] = DeviceInfoFields.Keys.ToArray(),
    };

    /// <summary>FTMS data characteristics of machines that are not bikes: treadmill, cross trainer, step climber, stair climber, rower.</summary>
    public static readonly Guid[] NotBikes = { Short(0x2ACD), Short(0x2ACE), Short(0x2ACF), Short(0x2AD0), Short(0x2AD1) };
}

/// <summary>One live link of ours: the device and every service object it holds open.</summary>
sealed class BleLink
{
    public BleLink(Peripheral peripheral) => Peripheral = peripheral;

    public Peripheral Peripheral { get; }
    public BluetoothLEDevice? Device;
    public readonly List<GattDeviceService> Services = new();
    public readonly List<(GattCharacteristic Characteristic, Windows.Foundation.TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs> Handler)> Subscribed = new();
    /// <summary>False until service discovery finishes, so an early status flicker is not taken for a drop.</summary>
    public bool Ready;

    public void Release()
    {
        foreach (var (characteristic, handler) in Subscribed)
        {
            try { characteristic.ValueChanged -= handler; } catch { }
        }
        Subscribed.Clear();
        foreach (var service in Services)
        {
            try { service.Dispose(); } catch { }
        }
        Services.Clear();
        try { Device?.Dispose(); } catch { }
        Device = null;
    }
}

/// <summary>
/// The Bluetooth layer: WinRT's advertisement watcher and GATT client in place of
/// CoreBluetooth. Every callback is marshalled onto the UI thread before it touches state.
/// </summary>
sealed partial class SensorStore
{
    public const string ShowAllKey = "showAllDevices";
    /// <summary>Devices the athlete connected and hasn't disconnected, kept across launches so the next launch links them again on its own. Dropped links and quitting keep them.</summary>
    private const string RememberedKey = "rememberedDevices";
    private readonly HashSet<ulong> remembered = new(Settings.Get<List<ulong>>(RememberedKey) ?? new());
    /// <summary>Remembered devices already tried since the last scan, so one that won't link isn't retried on every advertisement.</summary>
    private readonly HashSet<ulong> rememberedTried = new();

    private BluetoothLEAdvertisementWatcher? watcher;
    private Radio? radio;
    private bool bluetoothReady;
    /// <summary>Live links this process owns, keyed by address.</summary>
    private readonly Dictionary<ulong, BleLink> links = new();
    /// <summary>Services seen in each device's advertisements so far: they and the name can arrive in separate packets.</summary>
    private readonly Dictionary<ulong, HashSet<string>> advertised = new();
    private GattCharacteristic? controlPoint;
    /// <summary>The link whose control point we hold, so an ERG write reaches the trainer among several devices.</summary>
    private BleLink? controlLink;

    private bool HasControlPoint => controlPoint != null;
    /// <summary>Which dropped devices are being reconnected, and whether manual ERG comes back with the trainer (core/src/links.rs). The workout keeps running meanwhile.</summary>
    private readonly LinkSupervisor linkWatch = new();

    /// <summary>True while this process holds anything that must be released before exiting.</summary>
    public bool NeedsQuitTeardown => links.Count > 0;

    public bool BluetoothReady => bluetoothReady;

    /// <summary>Finds the adapter, watches its radio, and scans once it is on.</summary>
    public async void StartBluetooth()
    {
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            if (adapter == null || !adapter.IsLowEnergySupported)
            {
                Status = "Bluetooth unavailable (no Bluetooth LE adapter)";
                return;
            }
            try
            {
                BluetoothAdapterName = (await DeviceInformation.CreateFromIdAsync(adapter.DeviceId)).Name;
            }
            catch
            {
                BluetoothAdapterName = null;
            }
            radio = await adapter.GetRadioAsync();
            if (radio != null) radio.StateChanged += (_, _) => dispatcher.BeginInvoke(RadioChanged);
            RadioChanged();
        }
        catch (Exception error)
        {
            Status = $"Bluetooth unavailable ({error.Message})";
        }
    }

    private void RadioChanged()
    {
        var on = radio == null || radio.State == RadioState.On;
        if (on == bluetoothReady && Status != "Bluetooth starting…") return;
        bluetoothReady = on;
        Status = on ? "Ready" : $"Bluetooth unavailable ({radio?.State.ToString().ToLowerInvariant() ?? "off"})";
        if (on) Scan();
    }

    public void Scan()
    {
        if (!bluetoothReady) return;
        Peripherals.RemoveAll(p => !ConnectedIds.Contains(p.Address));
        SystemConnected.Clear();
        advertised.Clear();
        rememberedTried.Clear();
        Status = "Scanning…";
        // Devices Windows already holds a link to may have stopped advertising, so they
        // would never arrive through the watcher. Ask the system for them directly; they are
        // listed whatever their name: seeing every live link is the point.
        _ = ListSystemConnected();
        StopWatcher();
        watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        watcher.Received += (_, args) =>
        {
            var services = args.Advertisement.ServiceUuids.Select(uuid => uuid.ToString()).ToArray();
            var name = args.Advertisement.LocalName;
            var address = args.BluetoothAddress;
            var rssi = args.RawSignalStrengthInDBm;
            dispatcher.BeginInvoke(() => Discovered(address, string.IsNullOrWhiteSpace(name) ? null : name, services, rssi));
        };
        watcher.Stopped += (_, args) =>
        {
            if (args.Error == BluetoothError.Success) return;
            dispatcher.BeginInvoke(() => Status = $"Bluetooth unavailable ({args.Error})");
        };
        try
        {
            watcher.Start();
        }
        catch (Exception error)
        {
            Status = $"Bluetooth unavailable ({error.Message})";
        }
        NotifyChanged();
    }

    private void StopWatcher()
    {
        if (watcher == null) return;
        try { watcher.Stop(); } catch { }
        watcher = null;
    }

    private async Task ListSystemConnected()
    {
        try
        {
            var selector = BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected);
            foreach (var info in await DeviceInformation.FindAllAsync(selector))
            {
                using var device = await BluetoothLEDevice.FromIdAsync(info.Id);
                if (device == null) continue;
                var address = device.BluetoothAddress;
                var name = string.IsNullOrWhiteSpace(device.Name) ? info.Name : device.Name;
                await dispatcher.InvokeAsync(() =>
                {
                    SystemConnected.Add(address);
                    if (Peripherals.All(p => p.Address != address)) Peripherals.Add(new Peripheral(address, name));
                    ReconnectRemembered(address);
                    NotifyChanged();
                });
            }
        }
        catch (Exception error)
        {
            SessionLog.Shared.Warn("ble", $"Cannot list connected devices: {error.Message}");
        }
    }

    /// <summary>
    /// An advertisement. A name can arrive in a scan response after the services did, so a
    /// device turned away for having no name is reconsidered when one shows up.
    /// </summary>
    private void Discovered(ulong address, string? name, string[] services, short rssi)
    {
        var known = Peripherals.FirstOrDefault(p => p.Address == address);
        if (known != null)
        {
            if (name != null && known.Name != name)
            {
                known.Name = name;
                NotifyChanged();
            }
            ReconnectRemembered(address);
            return;
        }
        if (!advertised.TryGetValue(address, out var seen)) advertised[address] = seen = new HashSet<string>();
        seen.UnionWith(services);
        // A device connected last session is always listed, whatever the filter says.
        if (!remembered.Contains(address) && !TrainpaneMethods.DeviceAccepted(name, seen.ToArray(), Settings.GetBool(ShowAllKey))) return;
        var peripheral = new Peripheral(address, name);
        Peripherals.Add(peripheral);
        SessionLog.Shared.Info("ble", $"Found {name ?? "unnamed"} ({peripheral.ShortId}, RSSI {rssi})");
        ReconnectRemembered(address);
        NotifyChanged();
    }

    /// <summary>
    /// Links a device connected last session as soon as it shows itself, keeping the scan
    /// running so the rest of the devices still fill the list.
    /// </summary>
    private void ReconnectRemembered(ulong address)
    {
        if (!remembered.Contains(address) || links.ContainsKey(address) || !rememberedTried.Add(address)) return;
        if (Peripherals.FirstOrDefault(p => p.Address == address) is not Peripheral peripheral) return;
        SessionLog.Shared.Info("ble", $"Reconnecting {peripheral.DisplayName} from last session");
        Connect(peripheral, keepScanning: true);
    }

    private void SaveRemembered() => Settings.Set(RememberedKey, remembered.OrderBy(address => address).ToList());

    /// <summary>
    /// Adds a link to <paramref name="peripheral"/>, keeping any links the app already holds.
    /// A workout in progress keeps running, so a strap that joins late does not restart the clock.
    /// </summary>
    /// <param name="keepScanning">A remembered device linking on its own: leave the scan running.</param>
    public async void Connect(Peripheral peripheral, bool keepScanning = false)
    {
        if (links.ContainsKey(peripheral.Address)) return;
        if (!keepScanning) StopWatcher();
        if (remembered.Add(peripheral.Address)) SaveRemembered();
        var link = new BleLink(peripheral);
        links[peripheral.Address] = link;
        ConnectedIds.Add(peripheral.Address);
        Equipment.Connecting(EquipmentId(peripheral), peripheral.Name, Now);
        Status = $"Connecting to {peripheral.DisplayName}…";
        try
        {
            var device = await BluetoothLEDevice.FromBluetoothAddressAsync(peripheral.Address);
            if (device == null) throw new InvalidOperationException("the device did not answer");
            link.Device = device;
            if (string.IsNullOrWhiteSpace(peripheral.Name) && !string.IsNullOrWhiteSpace(device.Name)) peripheral.Name = device.Name;
            device.ConnectionStatusChanged += (sender, _) =>
            {
                var connected = sender.ConnectionStatus == BluetoothConnectionStatus.Connected;
                dispatcher.BeginInvoke(() => LinkStatusChanged(link, connected));
            };
            var result = await device.GetGattServicesAsync(BluetoothCacheMode.Uncached);
            if (!links.ContainsKey(peripheral.Address)) { link.Release(); return; }
            if (result.Status != GattCommunicationStatus.Success)
            {
                throw new InvalidOperationException(result.Status == GattCommunicationStatus.AccessDenied
                    ? "access denied" : $"service discovery failed ({result.Status})");
            }
            Status = $"Connected: {peripheral.DisplayName}";
            if (linkWatch.LinkUp(EquipmentId(peripheral), Now) is double away)
            {
                SessionLog.Shared.Info("ble", $"Reconnected {peripheral.DisplayName} after {away:0} s");
                Status = $"Reconnected: {peripheral.DisplayName}";
            }
            Equipment.Connected(EquipmentId(peripheral), peripheral.Name, Now);
            Equipment.Services(EquipmentId(peripheral), result.Services.Select(service => service.Uuid.ToString()).ToArray());
            foreach (var service in result.Services)
            {
                if (!BleUuid.Wanted.TryGetValue(service.Uuid, out var wanted))
                {
                    service.Dispose();
                    continue;
                }
                link.Services.Add(service);
                await SetUpService(link, service, wanted);
            }
            link.Ready = true;
            if (device.ConnectionStatus != BluetoothConnectionStatus.Connected)
            {
                SessionLog.Shared.Warn("ble", $"{peripheral.DisplayName} reports disconnected after setup");
            }
        }
        catch (Exception error)
        {
            if (links.ContainsKey(peripheral.Address))
            {
                Equipment.ConnectFailed(EquipmentId(peripheral));
                // Still within the wait for a dropped device: try again shortly.
                if (linkWatch.ConnectFailed(EquipmentId(peripheral), Now) is double retry)
                {
                    links.Remove(peripheral.Address);
                    link.Release();
                    await Task.Delay(TimeSpan.FromSeconds(retry));
                    if (linkWatch.IsWaiting(EquipmentId(peripheral)) && !links.ContainsKey(peripheral.Address)) Connect(peripheral);
                    return;
                }
                ClearPeripheralConnection(peripheral, $"Connection failed: {error.Message}");
                if (Snapshot.WorkoutActive && linkWatch.WorkoutShouldEnd((uint)links.Count)) StopWorkout();
            }
        }
    }

    private async Task SetUpService(BleLink link, GattDeviceService service, Guid[] wanted)
    {
        var name = link.Peripheral.DisplayName;
        var characteristics = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached);
        if (characteristics.Status != GattCommunicationStatus.Success)
        {
            SessionLog.Shared.Warn("ble", $"{name}: characteristics of {service.Uuid} unavailable ({characteristics.Status})");
            return;
        }
        // What kind of machine this is shows in which data characteristic it has.
        var machineData = characteristics.Characteristics.Select(c => c.Uuid).ToHashSet();
        foreach (var characteristic in characteristics.Characteristics.Where(c => wanted.Contains(c.Uuid)))
        {
            var properties = characteristic.CharacteristicProperties;
            if (BleUuid.DeviceInfoFields.TryGetValue(characteristic.Uuid, out var field))
            {
                await ReadDeviceInfo(link, characteristic, field);
                continue;
            }
            var notify = properties.HasFlag(GattCharacteristicProperties.Notify);
            var indicate = properties.HasFlag(GattCharacteristicProperties.Indicate);
            if (notify || indicate)
            {
                var uuid = characteristic.Uuid;
                Windows.Foundation.TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs> handler = (_, args) =>
                {
                    CryptographicBuffer.CopyToByteArray(args.CharacteristicValue, out byte[] bytes);
                    dispatcher.BeginInvoke(() => Received(uuid, bytes ?? Array.Empty<byte>(), link.Peripheral));
                };
                characteristic.ValueChanged += handler;
                link.Subscribed.Add((characteristic, handler));
                try
                {
                    var outcome = await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
                        notify ? GattClientCharacteristicConfigurationDescriptorValue.Notify : GattClientCharacteristicConfigurationDescriptorValue.Indicate);
                    if (outcome == GattCommunicationStatus.Success)
                    {
                        SessionLog.Shared.Info("ble", $"{name}: subscribed to {ShortUuid(uuid)}");
                    }
                    else
                    {
                        SessionLog.Shared.Warn("ble", $"{name}: subscribing to {ShortUuid(uuid)} failed ({outcome})");
                    }
                }
                catch (Exception error)
                {
                    SessionLog.Shared.Warn("ble", $"{name}: subscribing to {ShortUuid(uuid)} failed: {error.Message}");
                }
            }
            if (characteristic.Uuid == BleUuid.FitnessMachineControlPoint) MarkControlPoint(characteristic, link, machineData);
            if (characteristic.Uuid == BleUuid.ZwiftAsync) rideControllers.Add(link.Peripheral.Address);
            // A Zwift controller stays silent until it is greeted with RideOn, written after
            // the subscriptions above so no button message is missed.
            if (characteristic.Uuid == BleUuid.ZwiftSyncRx)
            {
                var option = properties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
                    ? GattWriteOption.WriteWithoutResponse : GattWriteOption.WriteWithResponse;
                try
                {
                    await characteristic.WriteValueWithResultAsync(CryptographicBuffer.CreateFromByteArray(TrainpaneMethods.ZwiftRideHandshake()), option);
                    SessionLog.Shared.Info("ble", $"{name}: sent RideOn");
                }
                catch (Exception error)
                {
                    SessionLog.Shared.Warn("ble", $"{name}: RideOn failed: {error.Message}");
                }
            }
        }
    }

    /// <summary>One Device Information value, into the equipment log and the session log.</summary>
    private async Task ReadDeviceInfo(BleLink link, GattCharacteristic characteristic, DeviceInfoField field)
    {
        if (!characteristic.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read)) return;
        try
        {
            var result = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached);
            if (result.Status != GattCommunicationStatus.Success) return;
            CryptographicBuffer.CopyToByteArray(result.Value, out byte[] bytes);
            bytes ??= Array.Empty<byte>();
            await dispatcher.InvokeAsync(() =>
            {
                Equipment.DeviceInfo(EquipmentId(link.Peripheral), field, bytes);
                SessionLog.Shared.Info("ble", $"{link.Peripheral.DisplayName}: {field} \"{System.Text.Encoding.UTF8.GetString(bytes).Trim('\0', ' ')}\"");
            });
        }
        catch (Exception error)
        {
            SessionLog.Shared.Warn("ble", $"{link.Peripheral.DisplayName}: reading {field} failed: {error.Message}");
        }
    }

    private void Received(Guid characteristic, byte[] bytes, Peripheral from)
    {
        if (characteristic == BleUuid.FitnessMachineControlPoint) HandleControlResponse(bytes, from);
        else if (characteristic == BleUuid.ZwiftAsync) ConsumeRideControls(bytes, from);
        else Consume(bytes, characteristic, from);
    }

    private void LinkStatusChanged(BleLink link, bool connected)
    {
        if (connected || !link.Ready || !links.ContainsKey(link.Peripheral.Address)) return;
        SessionLog.Shared.Warn("ble", $"{link.Peripheral.DisplayName} dropped");
        ClearPeripheralConnection(link.Peripheral, "Disconnected", dropped: true);
    }

    private void MarkControlPoint(GattCharacteristic characteristic, BleLink link, HashSet<Guid> machineData)
    {
        // TrainPane controls bike trainers only. Treadmills (and rowers, cross trainers and
        // climbers) expose the same FTMS control point, and a Stop on one would halt the
        // belt, so a machine that reports any of those data types is never controlled,
        // whoever made it. Their readings are still shown.
        var name = link.Peripheral.Name ?? "";
        if (machineData.Overlaps(BleUuid.NotBikes) || name.Contains("kickr run", StringComparison.OrdinalIgnoreCase))
        {
            SessionLog.Shared.Info("erg", $"{(name.Length > 0 ? name : "Machine")} isn't a bike trainer: not taking control");
            return;
        }
        var properties = characteristic.CharacteristicProperties;
        if (!properties.HasFlag(GattCharacteristicProperties.Write) && !properties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)) return;
        controlPoint = characteristic;
        controlLink = link;
        ErgAvailable = true;
        ErgStatus = "Trainer control available — request control to start";
        // Back after a drop mid-ride: take control again. An ERG plan writes its target on
        // the next tick; manual ERG goes back to the watts it held. Gears resend on their own.
        if (Snapshot.WorkoutActive && Snapshot.WorkoutMode == WorkoutMode.Biking)
        {
            if (Plan?.UsesErg() == true)
            {
                RequestErgControl();
            }
            else if (linkWatch.TakeResumeManualErg())
            {
                RequestErgControl();
                ErgEngaged = true;
                SetTargetPower(ErgTargetWatts);
            }
        }
        NotifyChanged();
    }

    private async void Send(byte[] command)
    {
        if (controlPoint is not GattCharacteristic characteristic)
        {
            ErgStatus = "Trainer control unavailable";
            return;
        }
        try
        {
            var result = await characteristic.WriteValueWithResultAsync(CryptographicBuffer.CreateFromByteArray(command), GattWriteOption.WriteWithResponse);
            if (result.Status != GattCommunicationStatus.Success) SessionLog.Shared.Warn("erg", $"Control point write failed ({result.Status})");
        }
        catch (Exception error)
        {
            SessionLog.Shared.Warn("erg", $"Control point write failed: {error.Message}");
        }
    }

    /// <param name="dropped">The device or the radio ended the link, not the athlete or the app.</param>
    private void ClearPeripheralConnection(Peripheral peripheral, string message, bool dropped = false)
    {
        if (!links.Remove(peripheral.Address, out var link)) return;
        Equipment.Disconnected(EquipmentId(peripheral), dropped, Now);
        link.Release();
        ConnectedIds.Remove(peripheral.Address);
        SystemConnected.Remove(peripheral.Address);
        // A controller that drops mid-turn must not leave the rider turning forever.
        RideSteer = 0;
        ridePressed.Remove(peripheral.Address);
        rideControllers.Remove(peripheral.Address);
        // If this device carried the trainer control point, ERG leaves with it.
        if (controlLink == link)
        {
            // A dropped trainer forgets it was being controlled; the plan driver and the
            // gears must forget too, so both write afresh once it's back.
            linkWatch.TrainerLost(dropped, Snapshot.WorkoutActive, ErgEngaged, Plan != null);
            planErg.Release(dropped ? "Trainer dropped — ERG resumes when it reconnects" : "Trainer disconnected");
            simGrade = null;
            controlPoint = null;
            controlLink = null;
            ErgAvailable = false;
            ErgEngaged = false;
            ErgStatus = "Connect a trainer to enable ERG";
        }
        // Drop this link's readings; any device still connected repaints its own fields
        // within a packet or two.
        ResetTelemetry();
        // A drop mid-workout is reconnected, not the end of the workout.
        if (linkWatch.LinkLost(EquipmentId(peripheral), dropped, Snapshot.WorkoutActive, Now))
        {
            Reconnect(peripheral);
            NotifyChanged();
            return;
        }
        // The last link leaving ends the workout — nothing is left to drive it.
        if (linkWatch.WorkoutShouldEnd((uint)links.Count)) StopWorkout();
        Status = message;
        NotifyChanged();
    }

    /// <summary>Asks for the link again and keeps the workout going; the workout tick gives up on it once the core says the wait has run out.</summary>
    private void Reconnect(Peripheral peripheral)
    {
        SessionLog.Shared.Info("ble", $"Reconnecting to {peripheral.DisplayName}");
        Connect(peripheral);
        Status = $"Reconnecting to {peripheral.DisplayName}…";
    }

    /// <summary>Devices waited for too long count as disconnected.</summary>
    private void GiveUpOnExpiredLinks()
    {
        foreach (var id in linkWatch.Expired(Now))
        {
            if (Peripherals.FirstOrDefault(p => EquipmentId(p) == id) is not Peripheral peripheral) continue;
            SessionLog.Shared.Warn("ble", $"{peripheral.DisplayName} didn't come back in {TrainpaneMethods.LinkGiveUpSeconds() / 60:0} minutes");
            if (links.ContainsKey(peripheral.Address)) ClearPeripheralConnection(peripheral, $"Lost {peripheral.DisplayName}");
            else if (Snapshot.WorkoutActive && linkWatch.WorkoutShouldEnd((uint)links.Count)) StopWorkout();
        }
    }

    /// <summary>Drops this app's link to <paramref name="peripheral"/>, releasing the trainer first if it is the one we drive.</summary>
    public async void Disconnect(Peripheral peripheral)
    {
        linkWatch.Cancel(EquipmentId(peripheral));
        // Disconnecting on purpose means don't bring it back next launch.
        if (remembered.Remove(peripheral.Address)) SaveRemembered();
        if (!links.TryGetValue(peripheral.Address, out var link)) return;
        if (controlLink == link && controlPoint != null)
        {
            Send(TrainpaneMethods.EncodeStop());
            await Task.Delay(300);
        }
        ClearPeripheralConnection(peripheral, $"Disconnected {peripheral.DisplayName}");
    }

    /// <summary>
    /// Releases the trainer from ERG, then drops every link. The FTMS Stop has to go out
    /// while the connection is still up, so teardown waits briefly for the write to land.
    /// </summary>
    public async Task QuitTeardown()
    {
        if (ErgAvailable && controlPoint != null)
        {
            ErgStatus = "Stopping ERG…";
            Send(TrainpaneMethods.EncodeStop());
        }
        SessionLog.Shared.Info("app", $"Quitting — releasing {links.Count} link(s)");
        await Task.Delay(400);
        Shutdown();
    }

    /// <summary>Drops every live link this process owns, so the trainer is released at once.</summary>
    public void Shutdown()
    {
        StopWatcher();
        foreach (var link in links.Values) link.Release();
        links.Clear();
        ConnectedIds.Clear();
        controlPoint = null;
        controlLink = null;
        ErgAvailable = false;
        ErgEngaged = false;
        workoutTimer.Stop();
    }

    private static string ShortUuid(Guid uuid)
    {
        var text = uuid.ToString().ToUpperInvariant();
        return text.EndsWith("-0000-1000-8000-00805F9B34FB") && text.StartsWith("0000") ? text[4..8] : text;
    }
}
