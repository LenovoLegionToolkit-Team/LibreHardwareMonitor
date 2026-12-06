// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// Partial Copyright (C) Michael Möller <mmoeller@openhardwaremonitor.org> and Contributors.
// All Rights Reserved.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LibreHardwareMonitor.Interop;
using Windows.Win32;
using Windows.Win32.Devices.DeviceAndDriverInstallation;
using Windows.Win32.Devices.Properties;
using Windows.Win32.Foundation;
using Windows.Win32.System.Power;

namespace LibreHardwareMonitor.Hardware.Gpu;

internal class NvidiaGroup : IGroup, IHardwareChanged
{
    private readonly Dictionary<NvApi.NvPhysicalGpuHandle, NvidiaGpu> _hardwareByHandle = new();
    private readonly List<Hardware> _hardware = [];
    private IHardware[] _hardwareSnapshot = [];
    private readonly StringBuilder _report = new();
    private readonly ISettings _settings;
    private readonly Func<bool> _shouldPausePolling;

    private CancellationTokenSource _cancellationTokenSource;
    private volatile bool _disposed;
    private Task _monitorTask;
    private bool _nvidiaWasAvailable;

    public NvidiaGroup(ISettings settings, Func<bool> shouldPausePolling)
    {
        _settings = settings;
        _shouldPausePolling = shouldPausePolling;

        _report.AppendLine("NvApi");
        _report.AppendLine();

        if (Software.OperatingSystem.IsUnix)
        {
            _report.AppendLine("Status: Not supported on Unix for NvApi group");
            _report.AppendLine();
            return;
        }

        RefreshHardware(raiseEvents: false);
        StartMonitorTask();
    }

    public event HardwareEventHandler HardwareAdded;

    public event HardwareEventHandler HardwareRemoved;

    public IReadOnlyList<IHardware> Hardware
    {
        get { return Volatile.Read(ref _hardwareSnapshot); }
    }

    public string GetReport() => _report.ToString();

    public void Close()
    {
        _disposed = true;

        _cancellationTokenSource?.Cancel();

        try
        {
            _monitorTask?.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
            // ignored
        }

        _cancellationTokenSource?.Dispose();
        _cancellationTokenSource = null;
        _monitorTask = null;

        var hardwareToClose = _hardware.ToList();

        _hardware.Clear();
        _hardwareByHandle.Clear();
        Volatile.Write(ref _hardwareSnapshot, []);

        foreach (Hardware gpu in hardwareToClose)
            gpu.Close();

        NvidiaML.Close();
    }

    private void StartMonitorTask()
    {
        CancellationTokenSource cts = new();
        _cancellationTokenSource = cts;

        CancellationToken token = cts.Token;

        _monitorTask = Task.Run(async () =>
                                {
                                    while (!token.IsCancellationRequested)
                                    {
                                        try
                                        {
                                            await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                                        }
                                        catch (TaskCanceledException)
                                        {
                                            break;
                                        }

                                        if (_disposed)
                                        {
                                            break;
                                        }

                                        RefreshHardware(raiseEvents: true);
                                    }
                                },
                                token);
    }

    private void RefreshHardware(bool raiseEvents)
    {
        if (_disposed)
        {
            return;
        }

        KernelPowerState powerState = GetKernelPowerState();
        if (powerState is KernelPowerState.LowPower or KernelPowerState.Unknown
            || (powerState == KernelPowerState.Active && _shouldPausePolling()))
        {
            return;
        }

        if (powerState == KernelPowerState.NotPresent || !TryEnumerateGpus(out NvApi.NvPhysicalGpuHandle[] handles, out int count))
        {
            if (_nvidiaWasAvailable)
            {
                NvidiaML.Close();
            }

            _nvidiaWasAvailable = false;
            RemoveAllHardware(raiseEvents);

            return;
        }

        // Driver was unavailable and came back: force NVML re-init
        if (!_nvidiaWasAvailable)
        {
            NvidiaML.Close();

            if (NvApi.NvAPI_GetInterfaceVersionString(out string version) == NvApi.NvStatus.OK)
            {
                _report.Append("Version: ");
                _report.AppendLine(version);
            }

            _report.Append("Number of GPUs: ");
            _report.AppendLine(count.ToString(CultureInfo.InvariantCulture));
            _report.AppendLine();
        }

        _nvidiaWasAvailable = true;

        IDictionary<NvApi.NvPhysicalGpuHandle, NvApi.NvDisplayHandle> displayHandles = GetDisplayHandles();

        HashSet<NvApi.NvPhysicalGpuHandle> currentSet = [.. handles.Take(count)];
        List<Hardware> removed = [];
        List<Hardware> added = [];

        foreach (KeyValuePair<NvApi.NvPhysicalGpuHandle, NvidiaGpu> pair in _hardwareByHandle.ToList())
        {
            if (!currentSet.Contains(pair.Key))
            {
                _hardwareByHandle.Remove(pair.Key);
                _hardware.Remove(pair.Value);
                removed.Add(pair.Value);
            }
        }

        for (int i = 0; i < count; ++i)
        {
            NvApi.NvPhysicalGpuHandle handle = handles[i];

            if (_hardwareByHandle.ContainsKey(handle))
                continue;

            displayHandles.TryGetValue(handle, out NvApi.NvDisplayHandle displayHandle);

            NvidiaGpu gpu = new(i, handle, displayHandle, _settings, ShouldPauseGpuPolling);
            _hardwareByHandle.Add(handle, gpu);
            _hardware.Add(gpu);
            added.Add(gpu);
        }

        if (added.Count != 0 || removed.Count != 0)
        {
            Volatile.Write(ref _hardwareSnapshot, _hardware.ToArray());
        }

        if (raiseEvents)
        {
            foreach (Hardware gpu in added)
                HardwareAdded?.Invoke(gpu);
        }

        foreach (Hardware gpu in removed)
        {
            if (raiseEvents)
                HardwareRemoved?.Invoke(gpu);

            gpu.Close();
        }
    }

    private void RemoveAllHardware(bool raiseEvents)
    {
        if (_hardware.Count == 0)
            return;

        List<Hardware> removed = _hardware.ToList();

        _hardware.Clear();
        _hardwareByHandle.Clear();
        Volatile.Write(ref _hardwareSnapshot, []);

        foreach (Hardware gpu in removed)
        {
            if (raiseEvents)
            {
                HardwareRemoved?.Invoke(gpu);
            }

            gpu.Close();
        }
    }

    private enum KernelPowerState
    {
        NotPresent,
        Active,
        LowPower,
        Unknown
    }

    private static unsafe KernelPowerState GetKernelPowerState()
    {
        using var devices = PInvoke.SetupDiGetClassDevs(PInvoke.GUID_DEVCLASS_DISPLAY, null, HWND.Null, SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_PRESENT);
        if (devices.IsInvalid)
            return KernelPowerState.Unknown;

        bool hasActiveDevice = false;
        bool hasInactiveDevice = false;
        bool hasUnknownDevice = false;
        byte[] buffer = new byte[512];

        for (uint index = 0; ; index++)
        {
            SP_DEVINFO_DATA device = new() { cbSize = (uint)sizeof(SP_DEVINFO_DATA) };
            if (!PInvoke.SetupDiEnumDeviceInfo(devices, index, ref device))
            {
                if (Marshal.GetLastWin32Error() != (int)WIN32_ERROR.ERROR_NO_MORE_ITEMS)
                    return KernelPowerState.Unknown;

                if (hasActiveDevice)
                    return KernelPowerState.Active;

                if (hasInactiveDevice)
                    return KernelPowerState.LowPower;

                return hasUnknownDevice ? KernelPowerState.Unknown : KernelPowerState.NotPresent;
            }

            PInvoke.SetupDiGetDeviceProperty(devices, device, PInvoke.DEVPKEY_Device_InstanceId, out _, null, out uint size, 0);
            if (size == 0)
            {
                hasUnknownDevice = true;
                continue;
            }

            if (size > buffer.Length)
                buffer = new byte[size];

            if (!PInvoke.SetupDiGetDeviceProperty(devices, device, PInvoke.DEVPKEY_Device_InstanceId, out var type, buffer.AsSpan(0, (int)size), out _, 0)
                || type != DEVPROPTYPE.DEVPROP_TYPE_STRING)
            {
                hasUnknownDevice = true;
                continue;
            }

            string id = Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0');
            if (!id.StartsWith(@"PCI\VEN_10DE&", StringComparison.OrdinalIgnoreCase))
                continue;

            if (PInvoke.CM_Get_DevNode_Status(out var status, out _, device.DevInst, 0) != CONFIGRET.CR_SUCCESS)
            {
                hasUnknownDevice = true;
                continue;
            }

            if ((status & CM_DEVNODE_STATUS_FLAGS.DN_HAS_PROBLEM) != 0)
                continue;

            switch (ReadDevNodePowerState(device.DevInst))
            {
                case KernelPowerState.Active:
                    hasActiveDevice = true;
                    break;
                case KernelPowerState.LowPower:
                    hasInactiveDevice = true;
                    break;
                default:
                    hasUnknownDevice = true;
                    break;
            }
        }
    }

    private unsafe bool ShouldPauseGpuPolling(string instanceId)
    {
        if (_disposed || _shouldPausePolling())
            return true;

        if (string.IsNullOrEmpty(instanceId))
            return GetKernelPowerState() != KernelPowerState.Active;

        fixed (char* id = instanceId)
        {
            return PInvoke.CM_Locate_DevNode(out uint devInst, (PWSTR)id, CM_LOCATE_DEVNODE_FLAGS.CM_LOCATE_DEVNODE_NORMAL) != CONFIGRET.CR_SUCCESS
                || ReadDevNodePowerState(devInst) != KernelPowerState.Active;
        }
    }

    private static unsafe KernelPowerState ReadDevNodePowerState(uint devInst)
    {
        CM_POWER_DATA powerData = default;
        uint size = (uint)sizeof(CM_POWER_DATA);
        var buffer = new Span<byte>(&powerData, sizeof(CM_POWER_DATA));
        if (PInvoke.CM_Get_DevNode_Property(devInst, PInvoke.DEVPKEY_Device_PowerData, out var type, buffer, ref size, 0) != CONFIGRET.CR_SUCCESS
            || type != DEVPROPTYPE.DEVPROP_TYPE_BINARY
            || size != sizeof(CM_POWER_DATA))
        {
            return KernelPowerState.Unknown;
        }

        return powerData.PD_MostRecentPowerState switch
        {
            DEVICE_POWER_STATE.PowerDeviceD0 => KernelPowerState.Active,
            DEVICE_POWER_STATE.PowerDeviceD1 or DEVICE_POWER_STATE.PowerDeviceD2 or DEVICE_POWER_STATE.PowerDeviceD3 => KernelPowerState.LowPower,
            _ => KernelPowerState.Unknown
        };
    }

    private static IDictionary<NvApi.NvPhysicalGpuHandle, NvApi.NvDisplayHandle> GetDisplayHandles()
    {
        Dictionary<NvApi.NvPhysicalGpuHandle, NvApi.NvDisplayHandle> displayHandles = [];

        if (NvApi.NvAPI_EnumNvidiaDisplayHandle == null || NvApi.NvAPI_GetPhysicalGPUsFromDisplay == null)
        {
            return displayHandles;
        }

        NvApi.NvStatus status = NvApi.NvStatus.OK;
        int i = 0;

        while (status == NvApi.NvStatus.OK)
        {
            NvApi.NvDisplayHandle displayHandle = new();
            status = NvApi.NvAPI_EnumNvidiaDisplayHandle(i, ref displayHandle);
            i++;

            if (status != NvApi.NvStatus.OK)
            {
                continue;
            }

            NvApi.NvPhysicalGpuHandle[] handlesFromDisplay = new NvApi.NvPhysicalGpuHandle[NvApi.MAX_PHYSICAL_GPUS];
            if (NvApi.NvAPI_GetPhysicalGPUsFromDisplay(displayHandle, handlesFromDisplay, out uint countFromDisplay) != NvApi.NvStatus.OK)
            {
                continue;
            }

            for (int j = 0; j < countFromDisplay; j++)
            {
                if (!displayHandles.ContainsKey(handlesFromDisplay[j]))
                {
                    displayHandles.Add(handlesFromDisplay[j], displayHandle);
                }
            }
        }

        return displayHandles;
    }

    private static bool TryEnumerateGpus(out NvApi.NvPhysicalGpuHandle[] handles, out int count)
    {
        handles = new NvApi.NvPhysicalGpuHandle[NvApi.MAX_PHYSICAL_GPUS];
        count = 0;

        NvApi.Initialize();

        if (!NvApi.IsAvailable || NvApi.NvAPI_EnumPhysicalGPUs == null)
        {
            return false;
        }

        NvApi.NvStatus status = NvApi.NvAPI_EnumPhysicalGPUs(handles, out count);
        return status == NvApi.NvStatus.OK && count > 0;
    }
}
