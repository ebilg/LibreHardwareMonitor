// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// All Rights Reserved.
//
// Implemented against cm-psu's cmpsu_parse_ascii() (github.com/Jannis234/cm-psu),
// which documents Cooler Master's MasterPlus wire format exactly:
//
//   The PSU pushes unsolicited 16-byte HID input reports continuously and on its
//   own schedule — one bracketed, null-terminated ASCII message per report,
//   "[<type><channel><value>]", with 1-indexed channels. Valid types: V(oltage),
//   I(current), T(emperature) — all three "nnn.n" with one decimal digit — R for
//   fan RPM (a bare integer), and P for the one power report that matters (P2,
//   "in/out" in whole watts; P1 is undocumented and ignored by cm-psu itself,
//   matching what MasterPlus's own UI shows).
//
// Because the PSU decides when to send which channel — not us — a single read per
// Update() tick would see one message and silently miss the other ~14 in between
// polls. So a background thread keeps draining the stream continuously into a small
// per-channel cache, and Update() (LHM's own timer, on LHM's own thread) just copies
// whatever is cached onto the Sensor objects. This is a genuinely different shape
// from CorsairPsu's request/response Update(), because this protocol is push, not
// pull.
//
// A channel this PSU never reports — "+12V2" is expected to stay silent on a
// single-rail unit, per cm-psu's own documented limitation — is simply never
// activated, rather than shown with an invented value.

using System;
using System.Globalization;
using System.Text;
using System.Threading;
using HidSharp;

namespace LibreHardwareMonitor.Hardware.Psu.CoolerMaster;

internal sealed class CoolerMasterPsu : Hardware
{
    private const int VoltageChannels = 5;
    private const int CurrentChannels = 5;
    private const int TempChannels = 2;

    // Labels and channel order are cm-psu's own (cmpsu_labels_ascii_voltage /
    // _current) — "+12V1" is listed last there deliberately, because that is
    // the rail present on a single-rail PSU; "+12V2" only exists on
    // multi-rail units and is expected to never activate on this one.
    private static readonly string[] VoltageLabels = { "V_AC", "+5V", "+3.3V", "+12V2", "+12V1" };
    private static readonly string[] CurrentLabels = { "I_AC", "I_+5V", "I_+3.3V", "I_+12V2", "I_+12V1" };

    private readonly HidStream _stream;
    private readonly Thread _readerThread;
    private volatile bool _running = true;

    // Guards everything below: the reader thread writes, Update() reads.
    private readonly object _lock = new();
    private readonly float?[] _voltage = new float?[VoltageChannels];
    private readonly float?[] _current = new float?[CurrentChannels];
    private readonly float?[] _temp = new float?[TempChannels];
    private float? _fan;
    private float? _powerIn;
    private float? _powerOut;

    private readonly Sensor[] _voltageSensors = new Sensor[VoltageChannels];
    private readonly Sensor[] _currentSensors = new Sensor[CurrentChannels];
    private readonly Sensor[] _tempSensors = new Sensor[TempChannels];
    private readonly Sensor _fanSensor;
    private readonly Sensor _powerInSensor;
    private readonly Sensor _powerOutSensor;

    public CoolerMasterPsu(HidDevice device, ISettings settings, int index)
        : base("Cooler Master PSU", new Identifier("psu", "coolermaster", index.ToString()), settings)
    {
        for (int i = 0; i < VoltageChannels; i++)
            _voltageSensors[i] = new Sensor(VoltageLabels[i], i, SensorType.Voltage, this, settings);
        for (int i = 0; i < CurrentChannels; i++)
            _currentSensors[i] = new Sensor(CurrentLabels[i], i, SensorType.Current, this, settings);
        for (int i = 0; i < TempChannels; i++)
            _tempSensors[i] = new Sensor($"Temperature #{i + 1}", i, SensorType.Temperature, this, settings);

        _fanSensor = new Sensor("Fan", 0, SensorType.Fan, this, settings);
        _powerInSensor = new Sensor("Input", 0, SensorType.Power, this, settings);
        _powerOutSensor = new Sensor("Output", 1, SensorType.Power, this, settings);

        _stream = device.Open();
        _readerThread = new Thread(ReadLoop) { IsBackground = true, Name = "CoolerMasterPsu reader" };
        _readerThread.Start();
    }

    public override HardwareType HardwareType => HardwareType.Psu;

    public override void Update()
    {
        lock (_lock)
        {
            for (int i = 0; i < VoltageChannels; i++)
                Apply(_voltageSensors[i], _voltage[i]);
            for (int i = 0; i < CurrentChannels; i++)
                Apply(_currentSensors[i], _current[i]);
            for (int i = 0; i < TempChannels; i++)
                Apply(_tempSensors[i], _temp[i]);

            Apply(_fanSensor, _fan);
            Apply(_powerInSensor, _powerIn);
            Apply(_powerOutSensor, _powerOut);
        }
    }

    private void Apply(Sensor sensor, float? value)
    {
        if (value is not float v)
            return; // never seen on the wire — an admitted gap, not a guess

        if (!sensor.Value.HasValue)
            ActivateSensor(sensor);

        sensor.Value = v;
    }

    public override void Close()
    {
        _running = false;

        try
        {
            _stream.Dispose(); // unblocks a Read() the reader thread may be sitting in
        }
        catch
        {
            // already gone
        }

        _readerThread.Join(1000);
        base.Close();
    }

    private void ReadLoop()
    {
        while (_running)
        {
            byte[] report;
            try
            {
                report = _stream.Read();
            }
            catch
            {
                return; // unplugged, or Close() disposed the stream above
            }

            if (report is { Length: > 0 })
                ParseAscii(report);
        }
    }

    // Locates the opening '[' rather than assuming it sits at buffer offset
    // 0 — cm-psu's own parser (data[1] holding the type character) implies
    // Linux's hidraw hands it the report with no leading report-id byte, and
    // whether HidSharp does the same on Windows for this device is not
    // something this fork can check without the hardware in hand. Scanning
    // for the bracket sidesteps needing to know either way.
    private void ParseAscii(byte[] buffer)
    {
        int start = Array.IndexOf(buffer, (byte)'[');
        if (start < 0)
            return;

        int end = Array.IndexOf(buffer, (byte)']', start);
        if (end < 0)
            return;

        string text = Encoding.ASCII.GetString(buffer, start, end - start + 1);
        // Shortest valid message is "[Rxn]" — brackets, type, one channel
        // digit, at least one value digit.
        if (text.Length < 5 || !char.IsDigit(text[2]))
            return;

        char type = text[1];
        int channel = text[2] - '1'; // the wire is 1-indexed
        string value = text.Substring(3, text.Length - 4); // strip "[T1" and the trailing "]"

        lock (_lock)
        {
            switch (type)
            {
                case 'V':
                    if (channel is >= 0 and < VoltageChannels && TryParseDecimal(value, out float v))
                        _voltage[channel] = v;
                    break;
                case 'I':
                    if (channel is >= 0 and < CurrentChannels && TryParseDecimal(value, out float i))
                        _current[channel] = i;
                    break;
                case 'T':
                    if (channel is >= 0 and < TempChannels && TryParseDecimal(value, out float t))
                        _temp[channel] = t;
                    break;
                case 'R':
                    // cm-psu only ever recognises fan channel 1 (index 0).
                    if (channel == 0 && TryParseDecimal(value, out float rpm))
                        _fan = rpm;
                    break;
                case 'P':
                    // Only "P2" (index 1) is meaningful — cm-psu ignores P1
                    // as undocumented, matching what MasterPlus itself shows.
                    if (channel == 1)
                    {
                        string[] parts = value.Split('/');
                        if (parts.Length == 2
                            && TryParseDecimal(parts[0], out float pin)
                            && TryParseDecimal(parts[1], out float pout))
                        {
                            _powerIn = pin;
                            _powerOut = pout;
                        }
                    }

                    break;
            }
        }
    }

    // "123.4" -> 123.4f, and just as correctly "5.2" or a zero-padded
    // "005.2" — unlike a fixed-width parse this does not need to guess
    // whether the firmware zero-pads short values, since cm-psu's own format
    // string documents the field width, not the padding convention it uses
    // on the wire.
    private static bool TryParseDecimal(string s, out float value)
    {
        return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
