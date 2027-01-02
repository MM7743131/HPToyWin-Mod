using System.Windows;
using System.Windows.Threading;
using HPToy.Core.Ble;
using HPToy.Core.Device;
using HPToy.Core.Objects;

namespace HPToy.Win.Services;

public sealed class HPToyAppService
{
    public static HPToyAppService Instance { get; } = new();

    public event Action? DeviceChanged;
    public event Action? ConnectionStateChanged;
    public event Action<string>? LogMessage;
    public event Action? PairingRequired;
    public event Action<short, short>? PresetChecksumMismatch;
    public event Action<int>? WriteProgress;
    public event Action? WriteCompleted;
    public event Action? FlashTransferRejected;

    public bool IsFlashTransferActive => BleClient.Instance.IsFlashTransferActive;

    private HPToyAppService()
    {
        BleClient.Instance.PostToUi = PostToUi;
        BleClient.Instance.StateChanged += _ => ConnectionStateChanged?.Invoke();
        BleClient.Instance.Log += msg => LogMessage?.Invoke(msg);
        BleClient.Instance.AutoMuteSyncExecutor = action => RunWithAutoMuteAsync(action);
        BleClient.Instance.PairingRequired += () => PairingRequired?.Invoke();
        BleClient.Instance.PresetChecksumMismatch += (d, a) => PresetChecksumMismatch?.Invoke(d, a);
        BleClient.Instance.WriteProgress += count => WriteProgress?.Invoke(count);
        BleClient.Instance.WriteCompleted += () => WriteCompleted?.Invoke();
        BleClient.Instance.DeviceSettingsImported += () => RunOnUi(() => DeviceChanged?.Invoke());
        BleClient.Instance.ClipFlagChanged += _ => RunOnUi(() => DeviceChanged?.Invoke());
        BleClient.Instance.FlashTransferRejected += () => FlashTransferRejected?.Invoke();
    }

    /// <summary>BLE callbacks arrive off the UI thread; never touch WPF from there.</summary>
    public static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action, DispatcherPriority.Normal);
    }

    private static void PostToUi(Action action) => RunOnUi(action);

    public void Initialize(string officialPresetsPath)
    {
        HiFiToyPresetManager.Instance.Initialize(officialPresetsPath);
        HiFiToyDeviceManager.Instance.Restore();
    }

    public HiFiToyDevice Device => HiFiToyDeviceManager.Instance.GetActiveDevice();

    public BleConnectionState ConnectionState => BleClient.Instance.State;

    public bool IsConnectionReady => BleClient.Instance.IsConnectionReady;

    public async Task ConnectAsync(BleDeviceInfo info)
    {
        var mac = BleClient.FormatMac(info.Address);
        var dev = HiFiToyDeviceManager.Instance.FindDeviceByMac(mac);
        if (dev == null)
        {
            dev = new HiFiToyDevice();
            dev.SetMac(mac);
        }

        dev.SetName(info.Name);
        dev.SetNewPDV21Hw(info.Name.Equals("PDV21Peripheral", StringComparison.Ordinal));
        if (dev.IsNewPDV21Hw())
            dev.GetOutputMode().SetHwSupported(true);
        HiFiToyDeviceManager.Instance.SetActiveDevice(dev);

        await BleClient.Instance.ConnectAsync(info.Address, dev, info.DeviceId);
        RunOnUi(() => DeviceChanged?.Invoke());
    }

    public async Task DisconnectAsync()
    {
        await BleClient.Instance.DisconnectAsync();
        RunOnUi(() => DeviceChanged?.Invoke());
    }

    public void SubmitPairingCode(int code)
    {
        Device.SetPairingCode(code);
        HiFiToyDeviceManager.Instance.Store();
        BleClient.Instance.StartPairedProcess(code);
    }

        // =========================================================================
    // Auto-Mute & IIR Filter Energy-Drain Tuning Constants
    // すべての切り替え操作（PEQ Bypass / 個別フィルタON・OFF / Type変更 / Import EQ / プリセット切替）がここを通ります
    // =========================================================================
    private const float AutoMuteFloorDb = -80.0f;       // ハードミュート直前に絞る音量 (dB)
    private const int AutoMuteFadeOutSteps = 1;         // 絞りのステップ数
    private const int AutoMuteFadeOutStepMs = 5;        // 絞りの1ステップ間隔 (ms)
    private const int AutoMuteEnergyDrainMs = 500;     // 完全無音化後、IIRフィルタ内部エネルギーが減衰するまでの待機時間 (ms)
    private const int AutoMuteFadeInSteps = 1;          // 戻しのステップ数
    private const int AutoMuteFadeInStepMs = 5;        // 戻しの1ステップ間隔 (ms)

    private readonly System.Threading.SemaphoreSlim _autoMuteLock = new(1, 1);

    public async System.Threading.Tasks.Task RunWithAutoMuteAsync(Action action, Func<Volume?>? targetVolumeProvider = null)
    {
        if (action == null) return;

        if (!IsConnectionReady)
        {
            action();
            return;
        }

        await _autoMuteLock.WaitAsync();
        try
        {
            var liveVol = Device.GetActivePreset()?.GetVolume();
            if (liveVol == null)
            {
                action();
                return;
            }

            var fadeVol = (Volume)liveVol.Clone();
            float initialDb = liveVol.GetDb();

            try
            {
                // 1. 定数ステップで素早く AutoMuteFloorDb (-80dB) まで絞る
                if (initialDb > AutoMuteFloorDb && AutoMuteFadeOutSteps > 0)
                {
                    for (int i = 1; i <= AutoMuteFadeOutSteps; i++)
                    {
                        float t = (float)i / AutoMuteFadeOutSteps;
                        float stepDb = initialDb + (AutoMuteFloorDb - initialDb) * t;
                        fadeVol.SetDb(stepDb);
                        fadeVol.SendToPeripheral(false);
                        if (AutoMuteFadeOutStepMs > 0)
                            await System.Threading.Tasks.Task.Delay(AutoMuteFadeOutStepMs);
                    }
                }

                // 2. ハードミュート(0x245)を確定し、ACK完了後に AutoMuteEnergyDrainMs (1200ms) 待機して完全無音状態を作る
                if (initialDb > Volume.HwMuteDb + 0.5f)
                {
                    fadeVol.SetDb(Volume.HwMuteDb);
                    fadeVol.SendToPeripheral(true);
                    await BleClient.Instance.WaitUntilBleIdleAsync(1500);
                    if (AutoMuteEnergyDrainMs > 0)
                        await System.Threading.Tasks.Task.Delay(AutoMuteEnergyDrainMs);
                }

                // 3. 完全無音状態でフィルタ／プリセットを1回で書き込み、全パケットの反映(ACK完了)を待機
                action();
                await BleClient.Instance.WaitUntilBleIdleAsync(4000);
            }
            finally
            {
                // 4. 書き込み完了後、定数ステップで元の音量（または新プリセットの音量）へ復帰
                var restoreVol = targetVolumeProvider?.Invoke() ?? Device.GetActivePreset()?.GetVolume() ?? liveVol;
                float targetDb = restoreVol.GetDb();
                var restoreFade = (Volume)restoreVol.Clone();

                if (targetDb > AutoMuteFloorDb && AutoMuteFadeInSteps > 1)
                {
                    for (int i = 1; i < AutoMuteFadeInSteps; i++)
                    {
                        float t = (float)i / AutoMuteFadeInSteps;
                        float stepDb = AutoMuteFloorDb + (targetDb - AutoMuteFloorDb) * t;
                        restoreFade.SetDb(stepDb);
                        restoreFade.SendToPeripheral(false);
                        if (AutoMuteFadeInStepMs > 0)
                            await System.Threading.Tasks.Task.Delay(AutoMuteFadeInStepMs);
                    }
                }

                restoreVol.SetDb(targetDb);
                restoreVol.SendToPeripheral(true);
                await BleClient.Instance.WaitUntilBleIdleAsync(1500);
            }
        }
        finally
        {
            _autoMuteLock.Release();
        }
    }

    public async void ApplyPreset(string presetName)
    {
        if (!IsConnectionReady)
        {
            Device.SetActiveKeyPreset(presetName);
            RunOnUi(() => DeviceChanged?.Invoke());
            return;
        }

        await RunWithAutoMuteAsync(
            () =>
            {
                Device.SetActiveKeyPreset(presetName);
                Device.GetActivePreset().StoreToPeripheral();
                RunOnUi(() => DeviceChanged?.Invoke());
            },
            () => Device.GetActivePreset()?.GetVolume());
    }

    public async void SendPresetToDevice()
    {
        if (!IsConnectionReady) return;
        await RunWithAutoMuteAsync(() =>
        {
            Device.GetActivePreset().StoreToPeripheral();
        });
    }

    public void ImportPresetFromDevice()
    {
        if (!IsConnectionReady) return;
        Device.ImportPreset(new PostAction(() =>
        {
            RunOnUi(() => DeviceChanged?.Invoke());
            ConnectionStateChanged?.Invoke();
        }));
    }

    public void PushActivePresetToDevice()
    {
        if (!IsConnectionReady) return;
        var expected = Device.GetActivePreset().GetChecksum();
        Device.GetActivePreset().StoreToPeripheral(new PostAction(() =>
        {
            BleClient.Instance.QueryDeviceChecksum(deviceCs =>
            {
                if (deviceCs == expected)
                {
                    Device.SetAckDeviceChecksum(deviceCs);
                    LogMessage?.Invoke($"推送成功，设备校验=0x{deviceCs:X4}");
                }
                else
                    LogMessage?.Invoke(
                        $"推送后校验仍不一致：设备=0x{deviceCs:X4}，应用=0x{expected:X4}");
            });
        }));
    }

    public void NotifyDeviceChanged() => RunOnUi(() => DeviceChanged?.Invoke());
}
