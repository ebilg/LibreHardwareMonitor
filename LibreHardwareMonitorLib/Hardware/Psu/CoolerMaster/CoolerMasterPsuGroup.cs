// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// All Rights Reserved.
//
// Implemented against the Linux kernel driver cm-psu by Jannis (github.com/Jannis234/cm-psu),
// which was itself built and tested against this exact PSU model. That driver's own
// header documents two incompatible protocols under one Cooler Master USB vendor id
// (0x2516) — an ASCII one used by MasterPlus, and a separate binary one used by
// MasterCtrl. Only the ASCII product id confirmed against a real V850 Gold i multi
// (0x0193, via Windows' own Get-PnpDevice) is included here. The other eleven ASCII
// product ids cm-psu lists, and the single binary-protocol id, are deliberately left
// out: none of them have been seen on real hardware from this fork, and shipping an
// unexercised code path against a live power supply for a model nobody has verified
// buys nothing.

using System.Collections.Generic;
using System.Linq;
using System.Text;
using HidSharp;

namespace LibreHardwareMonitor.Hardware.Psu.CoolerMaster;

public class CoolerMasterPsuGroup : IGroup
{
    // Cooler Master's ASCII protocol (MasterPlus), confirmed for the
    // V850 Gold i multi only — see the file header above.
    private static readonly int[] _productIds = { 0x0193 };

    private static readonly ushort _vendorId = 0x2516;
    private readonly List<IHardware> _hardware;
    private readonly StringBuilder _report;

    public CoolerMasterPsuGroup(ISettings settings)
    {
        _report = new StringBuilder();
        _report.AppendLine("Cooler Master V-series PSU Hardware");
        _report.AppendLine();

        _hardware = new List<IHardware>();
        foreach (HidDevice dev in DeviceList.Local.GetHidDevices(_vendorId))
        {
            if (_productIds.Contains(dev.ProductID))
            {
                var device = new CoolerMasterPsu(dev, settings, _hardware.Count);
                _hardware.Add(device);
                _report.AppendLine($"Device name: {device.Name}");
                _report.AppendLine();
            }
        }
    }

    public IReadOnlyList<IHardware> Hardware => _hardware;

    public void Close()
    {
        foreach (IHardware iHardware in _hardware)
        {
            if (iHardware is Hardware hardware)
                hardware.Close();
        }
    }

    public string GetReport()
    {
        return _report.ToString();
    }
}
