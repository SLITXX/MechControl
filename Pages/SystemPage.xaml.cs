using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MechControl.Controls;
using MechControl.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using Windows.Devices.Radios;

namespace MechControl.Pages;

/// <summary>
/// 系统页：无线、输入与外设开关。
/// EC 相关读写全部放到后台线程，UI 更新统一回 DispatcherQueue；
/// 刷新期间用 _syncing 挡住 Toggled，避免回填状态时反向写入。
/// </summary>
public sealed partial class SystemPage : UserControl
{
    private const string TouchpadStatusKey =
        @"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad\Status";

    private const uint WmSettingChange = 0x001A;
    private const uint SmtoAbortIfHung = 0x0002;
    private static readonly IntPtr HwndBroadcast = new(0xFFFF);

    private readonly DispatcherQueue _queue;
    private EcService? _ec;
    private bool _busy;
    private bool _syncing;

    private bool _radiosInitialized;
    private bool _radioDenied;
    private Radio? _wifiRadio;
    private Radio? _bluetoothRadio;

    // Win 键状态本地回退：EC 状态字节读不到时沿用最近一次写入结果。
    private bool _winKeyLocked;

    public SystemPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        Loaded += (_, _) =>
        {
            Refresh();
            _ = EnsureRadiosAsync();
        };
    }

    public void Attach(EcService ec)
    {
        _ec = ec;
        Refresh();
        _ = EnsureRadiosAsync();
    }

    // ── 刷新 ──

    private void Refresh()
    {
        _ = Task.Run(() =>
        {
            bool? touchpad = ReadTouchpadEnabled();
            bool camera = false;
            bool fnLock = false;
            bool winLock = _winKeyLocked;

            EcService? ec = _ec;
            if (ec is { IsOpen: true })
            {
                if (ec.TryRead(EcService.AddrCameraCutoff, out byte cam, out _))
                {
                    camera = (cam & 0x08) != 0;
                }

                if (ec.TryRead(EcService.AddrFnLock, out byte fn, out _))
                {
                    fnLock = (fn & 0x10) != 0;
                }

                winLock = ReadWinKeyLockedState(ec);
            }

            _queue.TryEnqueue(() =>
            {
                _winKeyLocked = winLock;

                bool touchpadAvailable = touchpad is not null;
                TouchpadSwitch.IsEnabled = touchpadAvailable;
                TouchpadSwitch.Opacity = touchpadAvailable ? 1 : 0.4;

                _syncing = true;
                if (touchpad is bool touchpadOn)
                {
                    TouchpadSwitch.IsOn = touchpadOn;
                }

                CameraSwitch.IsOn = camera;
                WinKeySwitch.IsOn = winLock;
                FnLockSwitch.IsOn = fnLock;

                if (_wifiRadio is not null)
                {
                    WifiSwitch.IsOn = IsRadioOn(_wifiRadio);
                }

                if (_bluetoothRadio is not null)
                {
                    BluetoothSwitch.IsOn = IsRadioOn(_bluetoothRadio);
                }

                _syncing = false;
            });
        });
    }

    /// <summary>
    /// Win 键真实状态由 STATUS_BYTE bit0 表示（EcService.IsWinKeyLocked）。
    /// TRIGGER_BYTE bit0 只是 0→1 边沿命令位，操作后通常恒为 1，只能作为兜底；
    /// 两者都读不到时沿用本地写入结果。
    /// </summary>
    private bool ReadWinKeyLockedState(EcService ec)
    {
        if (ec.IsWinKeyLocked() is bool locked)
        {
            return locked;
        }

        if (ec.TryRead(EcService.AddrTriggerByte, out byte trigger, out _))
        {
            return (trigger & 0x01) != 0;
        }

        return _winKeyLocked;
    }

    // ── Wi-Fi / 蓝牙 ──

    private async Task EnsureRadiosAsync()
    {
        if (_radiosInitialized)
        {
            return;
        }

        _radiosInitialized = true;

        try
        {
            RadioAccessStatus access = await Radio.RequestAccessAsync();
            if (access != RadioAccessStatus.Allowed)
            {
                _radioDenied = true;
                DisableRadioSwitches($"无线开关不可用：系统拒绝访问（{access}）");
                return;
            }

            var radios = await Radio.GetRadiosAsync();
            _wifiRadio = radios.FirstOrDefault(radio => radio.Kind == RadioKind.WiFi);
            _bluetoothRadio = radios.FirstOrDefault(radio => radio.Kind == RadioKind.Bluetooth);

            if (_wifiRadio is not null)
            {
                _wifiRadio.StateChanged += Radio_StateChanged;
            }

            if (_bluetoothRadio is not null)
            {
                _bluetoothRadio.StateChanged += Radio_StateChanged;
            }

            ApplyRadioAvailability();
            Refresh();
        }
        catch (Exception ex)
        {
            _radioDenied = true;
            DisableRadioSwitches($"无线开关不可用 · {ex.GetType().Name}");
        }
    }

    private void ApplyRadioAvailability()
    {
        if (_radioDenied)
        {
            return;
        }

        bool wifi = _wifiRadio is not null;
        bool bluetooth = _bluetoothRadio is not null;

        WifiSwitch.IsEnabled = wifi;
        WifiSwitch.Opacity = wifi ? 1 : 0.4;
        BluetoothSwitch.IsEnabled = bluetooth;
        BluetoothSwitch.Opacity = bluetooth ? 1 : 0.4;
    }

    private void DisableRadioSwitches(string message)
    {
        WifiSwitch.IsEnabled = false;
        WifiSwitch.Opacity = 0.4;
        BluetoothSwitch.IsEnabled = false;
        BluetoothSwitch.Opacity = 0.4;

        _syncing = true;
        WifiSwitch.IsOn = false;
        BluetoothSwitch.IsOn = false;
        _syncing = false;

        StatusLine.Error(StatusText, message);
    }

    private void Radio_StateChanged(Radio sender, object args)
    {
        _queue.TryEnqueue(() =>
        {
            if (_syncing)
            {
                return;
            }

            _syncing = true;
            if (_wifiRadio is not null)
            {
                WifiSwitch.IsOn = IsRadioOn(_wifiRadio);
            }

            if (_bluetoothRadio is not null)
            {
                BluetoothSwitch.IsOn = IsRadioOn(_bluetoothRadio);
            }

            _syncing = false;
        });
    }

    private async void Wifi_Toggled(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        await SetRadioStateAsync(_wifiRadio, WifiSwitch, "Wi-Fi");
    }

    private async void Bluetooth_Toggled(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        await SetRadioStateAsync(_bluetoothRadio, BluetoothSwitch, "蓝牙");
    }

    private async Task SetRadioStateAsync(Radio? radio, M3Switch toggle, string label)
    {
        bool target = toggle.IsOn;

        if (radio is null)
        {
            Revert(toggle, !target);
            StatusLine.Error(StatusText, $"{label}无线电不可用");
            return;
        }

        if (_busy)
        {
            Revert(toggle, !target);
            return;
        }

        _busy = true;
        try
        {
            RadioAccessStatus result = await radio.SetStateAsync(
                target ? RadioState.On : RadioState.Off);

            bool actual = IsRadioOn(radio);
            _syncing = true;
            toggle.IsOn = actual;
            _syncing = false;

            if (result == RadioAccessStatus.Allowed)
            {
                StatusLine.Clear(StatusText);
            }
            else
            {
                StatusLine.Error(StatusText, $"{label}切换被系统拒绝（{result}）");
            }
        }
        catch (Exception ex)
        {
            _syncing = true;
            toggle.IsOn = IsRadioOn(radio);
            _syncing = false;
            StatusLine.Error(StatusText, $"{label}切换失败 · {ex.GetType().Name}");
        }
        finally
        {
            _busy = false;
        }
    }

    private static bool IsRadioOn(Radio? radio)
    {
        try
        {
            return radio is not null && radio.State == RadioState.On;
        }
        catch
        {
            return false;
        }
    }

    // ── 触摸板（注册表）──

    private void Touchpad_Toggled(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        bool target = TouchpadSwitch.IsOn;
        if (_busy)
        {
            Revert(TouchpadSwitch, !target);
            return;
        }

        _busy = true;
        _ = Task.Run(() =>
        {
            bool ok = WriteTouchpadEnabled(target, out string log);
            _queue.TryEnqueue(() =>
            {
                _busy = false;
                if (ok)
                {
                    StatusLine.Clear(StatusText);
                }
                else
                {
                    Revert(TouchpadSwitch, !target);
                    StatusLine.Error(StatusText, log);
                }
            });
        });
    }

    private static bool? ReadTouchpadEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(TouchpadStatusKey);
            if (key?.GetValue("Enabled") is int value)
            {
                return value != 0;
            }
        }
        catch
        {
        }

        return null;
    }

    private static bool WriteTouchpadEnabled(bool enabled, out string log)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                TouchpadStatusKey, writable: true);

            if (key is null)
            {
                log = "未找到触摸板设置项";
                return false;
            }

            key.SetValue("Enabled", enabled ? 1 : 0, RegistryValueKind.DWord);
            BroadcastTouchpadChange();

            log = enabled ? "触摸板已开启" : "触摸板已关闭";
            return true;
        }
        catch (Exception ex)
        {
            log = $"触摸板写入失败 · {ex.GetType().Name}";
            return false;
        }
    }

    /// <summary>通知系统设置已变化，让触摸板驱动立即重新读取。</summary>
    private static void BroadcastTouchpadChange()
    {
        try
        {
            SendMessageTimeout(HwndBroadcast, WmSettingChange, IntPtr.Zero,
                TouchpadStatusKey, SmtoAbortIfHung, 1000, out _);
        }
        catch
        {
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, IntPtr wParam, string lParam,
        uint flags, uint timeout, out IntPtr result);

    // ── 摄像头 / Win 键 / Fn lock（EC）──

    private void Camera_Toggled(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        bool target = CameraSwitch.IsOn;
        EcService? ec = _ec;

        if (ec is not { IsOpen: true })
        {
            Revert(CameraSwitch, !target);
            StatusLine.Error(StatusText, "EC 未连接");
            return;
        }

        if (_busy)
        {
            Revert(CameraSwitch, !target);
            return;
        }

        _busy = true;
        _ = Task.Run(() =>
        {
            bool ok;
            string log;
            try
            {
                ok = ec.TryRead(EcService.AddrCameraCutoff, out byte current, out _) &&
                     ec.TryWrite(EcService.AddrCameraCutoff,
                         target ? (byte)(current | 0x08) : (byte)(current & ~0x08), out _);
                log = ok ? $"摄像头断电已{(target ? "开启" : "关闭")}" : "摄像头断电写入失败";
            }
            catch (Exception ex)
            {
                ok = false;
                log = $"摄像头断电写入失败 · {ex.GetType().Name}";
            }

            _queue.TryEnqueue(() =>
            {
                _busy = false;
                if (ok)
                {
                    StatusLine.Clear(StatusText);
                }
                else
                {
                    Revert(CameraSwitch, !target);
                    StatusLine.Error(StatusText, log);
                }
            });
        });
    }

    private void WinKey_Toggled(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        bool target = WinKeySwitch.IsOn;
        EcService? ec = _ec;

        if (ec is not { IsOpen: true })
        {
            Revert(WinKeySwitch, !target);
            StatusLine.Error(StatusText, "EC 未连接");
            return;
        }

        if (_busy)
        {
            Revert(WinKeySwitch, !target);
            return;
        }

        _busy = true;
        _ = Task.Run(() =>
        {
            bool ok;
            string log;
            try
            {
                ok = ec.SetWinKeyLock(target, out log);
            }
            catch (Exception ex)
            {
                ok = false;
                log = $"Win 键写入失败 · {ex.GetType().Name}";
            }

            bool actual = ReadWinKeyLockedState(ec);
            _queue.TryEnqueue(() =>
            {
                _busy = false;
                _winKeyLocked = actual;
                _syncing = true;
                WinKeySwitch.IsOn = actual;
                _syncing = false;

                if (ok)
                {
                    StatusLine.Clear(StatusText);
                }
                else
                {
                    StatusLine.Error(StatusText, $"Win 键写入失败 · {log}");
                }
            });
        });
    }

    private void FnLock_Toggled(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        bool target = FnLockSwitch.IsOn;
        EcService? ec = _ec;

        if (ec is not { IsOpen: true })
        {
            Revert(FnLockSwitch, !target);
            StatusLine.Error(StatusText, "EC 未连接");
            return;
        }

        if (_busy)
        {
            Revert(FnLockSwitch, !target);
            return;
        }

        _busy = true;
        _ = Task.Run(() =>
        {
            bool ok;
            string log;
            try
            {
                ok = ec.SetFnLock(target, out log);
            }
            catch (Exception ex)
            {
                ok = false;
                log = $"功能键写入失败 · {ex.GetType().Name}";
            }

            // 写后回读，以 EC 实际状态为准。
            bool? actual = ec.IsFnLocked();
            _queue.TryEnqueue(() =>
            {
                _busy = false;
                _syncing = true;
                FnLockSwitch.IsOn = actual ?? (ok ? target : !target);
                _syncing = false;

                if (ok)
                {
                    StatusLine.Clear(StatusText);
                }
                else
                {
                    StatusLine.Error(StatusText, $"功能键写入失败 · {log}");
                }
            });
        });
    }

    private void Revert(M3Switch toggle, bool value)
    {
        _syncing = true;
        toggle.IsOn = value;
        _syncing = false;
    }
}
