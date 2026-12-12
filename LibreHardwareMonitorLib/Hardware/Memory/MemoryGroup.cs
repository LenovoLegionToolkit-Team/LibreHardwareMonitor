// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// Partial Copyright (C) Michael Möller <mmoeller@openhardwaremonitor.org> and Contributors.
// All Rights Reserved.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using BlackSharp.Hardware.Abstractions.Events;
using BlackSharp.Hardware.Memory.Access;
using BlackSharp.Hardware.Memory.Hardware;
using BlackSharp.Hardware.Memory.Provider;
using LibreHardwareMonitor.KernelDriver;
using PawnIoMemorySMBusTransport = LibreHardwareMonitor.KernelDriver.PawnIo.PawnIoMemorySMBusTransport;

namespace LibreHardwareMonitor.Hardware.Memory;

internal class MemoryGroup : IGroup, IHardwareChanged
{
    private readonly object _lock = new();
    private readonly Dictionary<string, DimmMemory> _dimms = new(StringComparer.OrdinalIgnoreCase);
    private readonly IMemoryHardwareAccess _access;
    private MemoryHardwareProvider _provider;
    private readonly ISettings _settings;
    private volatile List<Hardware> _hardware;
    private Exception _lastException;
    private bool _disposed;

    public MemoryGroup(ISettings settings)
    {
        _settings = settings;

        _hardware = [new VirtualMemory(settings), new TotalMemory(settings)];

        try
        {
            _access = HardwareDriver.Instance.CreateMemory();
            if (_access?.SMBus == null)
            {
                return;
            }

            _provider = new MemoryHardwareProvider(_access);
            _provider.HardwareChanged += OnHardwareChanged;
        }
        catch (Exception ex)
        {
            _lastException = ex;
            return;
        }

        DiscoverMemoryHardware();
    }

    public event HardwareEventHandler HardwareAdded;
    public event HardwareEventHandler HardwareRemoved;

    public IReadOnlyList<IHardware> Hardware => _hardware;

    public string GetReport()
    {
        StringBuilder report = new();
        report.AppendLine("Memory Report:");

        if (_lastException != null)
        {
            report.AppendLine($"Error while detecting memory: {_lastException.Message}");
        }

        foreach (Hardware hardware in _hardware)
        {
            report.AppendLine($"{hardware.Name} ({hardware.Identifier}):");
            report.AppendLine();
            report.AppendLine(hardware.GetReport());

            foreach (ISensor sensor in hardware.Sensors)
            {
                report.AppendLine($"{sensor.Name}: {sensor.Value?.ToString() ?? "No value"}");
            }
        }

        return report.ToString();
    }

    public void Close()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_provider != null)
            {
                _provider.HardwareChanged -= OnHardwareChanged;
            }
        }

        lock (_lock)
        {
            foreach (Hardware ram in _hardware)
            {
                ram.Close();
            }

            _dimms.Clear();
            _hardware = [];
        }
    }

    private void DiscoverMemoryHardware()
    {
        try
        {
            lock (_lock)
            {
                if (_disposed || _provider == null)
                {
                    return;
                }

                var modules = DiscoverModules(_provider, _access);
                if (modules.Count == 0 && _access.SMBus is PawnIoMemorySMBusTransport primary && primary.TryCreateAuxFallback() is { } aux)
                {
                    var auxProvider = new MemoryHardwareProvider(aux);
                    try
                    {
                        var auxModules = DiscoverModules(auxProvider, aux);
                        if (auxModules.Count > 0)
                        {
                            _provider.HardwareChanged -= OnHardwareChanged;
                            _provider = auxProvider;
                            _provider.HardwareChanged += OnHardwareChanged;
                            modules = auxModules;
                        }
                        else
                        {
                            primary.DiscardAuxFallback();
                        }
                    }
                    catch
                    {
                        primary.DiscardAuxFallback();
                        throw;
                    }
                }
                _lastException = null;

                foreach (MemoryHardware module in modules)
                {
                    AddDimm(module, false);
                }
            }
        }
        catch (Exception ex)
        {
            _lastException = ex;
            Debug.Assert(false, "Exception while detecting RAM: " + ex.Message);
        }
    }

    private static IReadOnlyList<MemoryHardware> DiscoverModules(MemoryHardwareProvider provider, IMemoryHardwareAccess access)
    {
        try
        {
            return provider.DiscoverMemoryHardware();
        }
        finally
        {
            if (access?.SMBus is PawnIoMemorySMBusTransport transport)
                transport.EndDiscovery();
        }
    }

    private void OnHardwareChanged(object sender, HardwareChangedEventArgs<MemoryHardware> e)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            switch (e.ChangeType)
            {
                case HardwareChangeType.Added:
                    AddDimm(e.Hardware, true);
                    break;
                case HardwareChangeType.Removed:
                    RemoveDimm(e.Hardware.ID);
                    break;
            }
        }
    }

    private void AddDimm(MemoryHardware module, bool raiseEvent)
    {
        if (_dimms.ContainsKey(module.ID))
        {
            return;
        }

        var dimm = new DimmMemory(module, _settings);

        _dimms.Add(module.ID, dimm);
        _hardware = [.. _hardware, dimm];

        if (raiseEvent)
        {
            HardwareAdded?.Invoke(dimm);
        }
    }

    private void RemoveDimm(string hardwareId)
    {
        if (!_dimms.TryGetValue(hardwareId, out DimmMemory dimm))
        {
            return;
        }

        _dimms.Remove(hardwareId);
        _hardware = _hardware.FindAll(hardware => !ReferenceEquals(hardware, dimm));

        try
        {
            HardwareRemoved?.Invoke(dimm);
        }
        finally
        {
            dimm.Close();
        }
    }
}
