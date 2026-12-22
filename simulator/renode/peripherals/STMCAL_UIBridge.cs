//
// STMCAL board wiring and D991CN LCD model for Renode.
//
// The host-facing register aperture only changes external switch state and
// reads the LCD controller's display RAM.  Firmware state is never patched:
// keys reach the MCU through GPIO pad levels and LCD pixels are produced only
// by i8080 bus cycles observed on the board pins.
//

using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public class UIBridge : IBytePeripheral, IDoubleWordPeripheral, IKnownSize
    {
        public UIBridge(IMachine machine)
        {
            Current = this;
            Reset();
        }

        public void Reset()
        {
            lock(locker)
            {
                Array.Clear(keyMatrix, 0, keyMatrix.Length);
                Array.Clear(lcdRam, 0, lcdRam.Length);
                onKeyPressed = false;
                lcdDirty = false;
                poweredOff = false;
                Array.Clear(gpioModer, 0, gpioModer.Length);
                Array.Clear(gpioPupdr, 0, gpioPupdr.Length);
                Array.Clear(gpioOdr, 0, gpioOdr.Length);
                lcdSignalsInitialized = false;
                lcdPreviousWrHigh = true;
                lcdPreviousCsLow = false;
                lcdPage = 0;
                lcdColumn = 0;
                lcdColumnHigh = 0;
                lcdColumnLow = 0;
                lcdTouched = false;
                lcdDisplayEnabled = false;
                lcdEntireDisplayOn = false;
                keypadSampleCount = 0;
                lcdFrameCounter = 0;
                PublishExternalGpioInputsLocked();
            }
        }

        public byte ReadByte(long offset)
        {
            lock(locker)
            {
                if(offset >= KeyMatrixOffset && offset < KeyMatrixOffset + KeyMatrixLength)
                {
                    return keyMatrix[offset - KeyMatrixOffset];
                }

                if(offset == OnKeyOffset)
                {
                    return onKeyPressed ? (byte)1 : (byte)0;
                }

                if(offset == LcdDirtyOffset)
                {
                    return lcdDirty ? (byte)1 : (byte)0;
                }

                if(offset == LcdCacheValidOffset)
                {
                    return 1;
                }

                if(offset == PoweredOffOffset)
                {
                    return poweredOff ? (byte)1 : (byte)0;
                }

                if(offset >= LcdFramebufferOffset && offset < LcdFramebufferOffset + LcdFramebufferSize)
                {
                    if(!lcdDisplayEnabled)
                    {
                        return 0;
                    }
                    if(lcdEntireDisplayOn)
                    {
                        return 0xFF;
                    }
                    return lcdRam[offset - LcdFramebufferOffset];
                }

                if(offset >= (long)Registers.Magic && offset < (long)Registers.Magic + 4)
                {
                    return Magic.GetByte((int)(offset - (long)Registers.Magic));
                }

                if(offset >= (long)Registers.Version && offset < (long)Registers.Version + 4)
                {
                    return Version.GetByte((int)(offset - (long)Registers.Version));
                }

                if(offset >= (long)Registers.KeypadSamples && offset < (long)Registers.KeypadSamples + 4)
                {
                    return keypadSampleCount.GetByte((int)(offset - (long)Registers.KeypadSamples));
                }

                if(offset >= (long)Registers.LcdFramesCaptured && offset < (long)Registers.LcdFramesCaptured + 4)
                {
                    return lcdFrameCounter.GetByte((int)(offset - (long)Registers.LcdFramesCaptured));
                }
            }

            return 0;
        }

        public void WriteByte(long offset, byte value)
        {
            lock(locker)
            {
                if(offset >= KeyMatrixOffset && offset < KeyMatrixOffset + KeyMatrixLength)
                {
                    keyMatrix[offset - KeyMatrixOffset] = value != 0 ? (byte)1 : (byte)0;
                    PublishExternalGpioInputsLocked();
                    return;
                }

                if(offset == OnKeyOffset)
                {
                    onKeyPressed = value != 0;
                    PublishExternalGpioInputsLocked();
                    return;
                }

                if(offset == LcdDirtyOffset && value == 0)
                {
                    lcdDirty = false;
                    return;
                }
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                switch((Registers)offset)
                {
                case Registers.Magic:
                    return Magic;
                case Registers.Version:
                    return Version;
                case Registers.KeypadSamples:
                    return keypadSampleCount;
                case Registers.LcdFramesCaptured:
                    return lcdFrameCounter;
                default:
                    break;
                }
            }

            uint value = 0;
            for(var i = 0; i < 4; i++)
            {
                value |= (uint)ReadByte(offset + i) << (8 * i);
            }
            return value;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            for(var i = 0; i < 4; i++)
            {
                WriteByte(offset + i, (byte)((value >> (8 * i)) & 0xff));
            }
        }

        public void SetKey(int row, int column, bool pressed)
        {
            if(row < 0 || row >= KeyRows || column < 0 || column >= KeyColumns)
            {
                this.WarningLog("Ignoring key outside matrix: row {0}, column {1}", row, column);
                return;
            }
            lock(locker)
            {
                keyMatrix[row * KeyColumns + column] = pressed ? (byte)1 : (byte)0;
                PublishExternalGpioInputsLocked();
            }
        }

        public void SetFxKeyCode(int fxKeyCode, bool pressed)
        {
            if(!fxKeyToMatrix.TryGetValue(fxKeyCode, out var position))
            {
                this.WarningLog("Ignoring unknown FX key code 0x{0:X}", fxKeyCode);
                return;
            }
            SetKey(position.Row, position.Column, pressed);
        }

        public void SetOnKey(bool pressed)
        {
            lock(locker)
            {
                onKeyPressed = pressed;
                PublishExternalGpioInputsLocked();
            }
        }

        public void ReleaseAllKeys()
        {
            lock(locker)
            {
                Array.Clear(keyMatrix, 0, keyMatrix.Length);
                onKeyPressed = false;
                PublishExternalGpioInputsLocked();
            }
        }

        public void OnGpioChanged(char port, uint moder, uint pupdr, uint odr)
        {
            lock(locker)
            {
                var index = PortIndex(port);
                if(index < 0)
                {
                    return;
                }

                gpioModer[index] = moder;
                gpioPupdr[index] = pupdr;
                gpioOdr[index] = odr & GpioPinMask;
                UpdatePowerHoldLocked();
                UpdateLcdBusLocked();
                PublishExternalGpioInputsLocked();
            }
        }

        public uint GetGpioIdr(char port, uint moder, uint pupdr, uint odr, uint defaultValue)
        {
            lock(locker)
            {
                var normalizedPort = char.ToUpperInvariant(port);
                var index = PortIndex(normalizedPort);
                if(index >= 0)
                {
                    gpioModer[index] = moder;
                    gpioPupdr[index] = pupdr;
                    gpioOdr[index] = odr & GpioPinMask;
                }

                var value = defaultValue & GpioPinMask;
                if(normalizedPort == KeyOnLine.Port)
                {
                    value = SetPin(value, KeyOnLine.Pin, !onKeyPressed);
                }

                if(PortHasKeypadColumn(normalizedPort))
                {
                    value = ResolveKeypadColumnsLocked(normalizedPort, value);
                    keypadSampleCount++;
                }

                return value;
            }
        }

        public void MarkPoweredOff()
        {
            lock(locker)
            {
                poweredOff = true;
            }
        }

        public void MarkPoweredOn()
        {
            lock(locker)
            {
                poweredOff = false;
            }
        }

        public void ClearLcdDirty()
        {
            lock(locker)
            {
                lcdDirty = false;
            }
        }

        public void PublishExternalGpioInputs()
        {
            lock(locker)
            {
                PublishExternalGpioInputsLocked();
            }
        }

        public long Size => PeripheralSize;

        private void MarkCapturedLcdDirtyLocked()
        {
            lcdDirty = true;
            lcdFrameCounter++;
        }

        private uint ResolveKeypadColumnsLocked(char port, uint value)
        {
            for(var column = 0; column < KeyColumns; column++)
            {
                var line = keyColumnPins[column];
                if(line.Port == port && IsKeypadColumnPulledLowLocked(column))
                {
                    value &= ~(1U << line.Pin);
                }
            }

            return value;
        }

        private bool IsKeyRowDrivenLowLocked(int row)
        {
            var line = keyRowPins[row];
            var index = PortIndex(line.Port);
            if(index < 0)
            {
                return false;
            }

            return GetPinMode(gpioModer[index], line.Pin) == GpioModeOutput
                && (gpioOdr[index] & (1U << line.Pin)) == 0;
        }

        // Resolve the passive switch network rather than directly injecting a
        // key into firmware state.  Walking the bipartite row/column graph also
        // reproduces diode-less matrix ghosting for multi-key combinations.
        private bool IsKeypadColumnPulledLowLocked(int targetColumn)
        {
            var visitedRows = new bool[KeyRows];
            var visitedColumns = new bool[KeyColumns];
            var pendingRows = new Queue<int>();
            var pendingColumns = new Queue<int>();

            for(var row = 0; row < KeyRows; row++)
            {
                if(IsKeyRowDrivenLowLocked(row))
                {
                    visitedRows[row] = true;
                    pendingRows.Enqueue(row);
                }
            }

            while(pendingRows.Count != 0 || pendingColumns.Count != 0)
            {
                while(pendingRows.Count != 0)
                {
                    var row = pendingRows.Dequeue();
                    for(var column = 0; column < KeyColumns; column++)
                    {
                        if(keyMatrix[row * KeyColumns + column] != 0 && !visitedColumns[column])
                        {
                            visitedColumns[column] = true;
                            pendingColumns.Enqueue(column);
                        }
                    }
                }

                while(pendingColumns.Count != 0)
                {
                    var column = pendingColumns.Dequeue();
                    for(var row = 0; row < KeyRows; row++)
                    {
                        if(keyMatrix[row * KeyColumns + column] != 0 && !visitedRows[row])
                        {
                            visitedRows[row] = true;
                            pendingRows.Enqueue(row);
                        }
                    }
                }
            }

            return visitedColumns[targetColumn];
        }

        private void PublishExternalGpioInputsLocked()
        {
            BoardSignalBus.PublishGpioInput(KeyOnLine.Port, KeyOnLine.Pin, !onKeyPressed);

            for(var column = 0; column < KeyColumns; column++)
            {
                var line = keyColumnPins[column];
                BoardSignalBus.PublishGpioInput(
                    line.Port,
                    line.Pin,
                    !IsKeypadColumnPulledLowLocked(column));
            }
        }

        private static bool PortHasKeypadColumn(char port)
        {
            for(var column = 0; column < keyColumnPins.Length; column++)
            {
                if(keyColumnPins[column].Port == port)
                {
                    return true;
                }
            }
            return false;
        }

        private void UpdatePowerHoldLocked()
        {
            var portB = PortIndex('B');
            if(portB < 0)
            {
                return;
            }

            if(GetPinMode(gpioModer[portB], PowerHoldPin) != GpioModeOutput)
            {
                return;
            }

            poweredOff = (gpioOdr[portB] & (1U << PowerHoldPin)) == 0;
        }

        private void UpdateLcdBusLocked()
        {
            var rstHigh = ReadOutputPinLocked(LcdRstLine, true);
            var csLow = !ReadOutputPinLocked(LcdCsLine, true);
            var wrHigh = ReadOutputPinLocked(LcdWrLine, true);
            var rsHigh = ReadOutputPinLocked(LcdRsLine, false);

            if(!lcdSignalsInitialized)
            {
                lcdSignalsInitialized = true;
                lcdPreviousWrHigh = wrHigh;
                lcdPreviousCsLow = csLow;
                return;
            }

            if(!rstHigh)
            {
                ResetCapturedLcdLocked();
            }
            else if(!lcdPreviousWrHigh && wrHigh && csLow)
            {
                LatchLcdWriteLocked(rsHigh, ReadLcdDataBusLocked());
            }

            if(lcdPreviousCsLow && !csLow && lcdTouched)
            {
                lcdTouched = false;
                MarkCapturedLcdDirtyLocked();
            }

            lcdPreviousWrHigh = wrHigh;
            lcdPreviousCsLow = csLow;
        }

        private void ResetCapturedLcdLocked()
        {
            Array.Clear(lcdRam, 0, lcdRam.Length);
            lcdPage = 0;
            lcdColumn = 0;
            lcdColumnHigh = 0;
            lcdColumnLow = 0;
            lcdDisplayEnabled = false;
            lcdEntireDisplayOn = false;
            lcdTouched = true;
        }

        private void LatchLcdWriteLocked(bool isData, byte value)
        {
            if(isData)
            {
                var offset = (lcdPage * LcdWidth) + lcdColumn;
                if(offset >= 0 && offset < lcdRam.Length)
                {
                    lcdRam[offset] = value;
                    lcdTouched = true;
                }
                lcdColumn++;
                return;
            }

            HandleLcdCommandLocked(value);
        }

        private void HandleLcdCommandLocked(byte command)
        {
            if((command & 0xF8) == 0xB0)
            {
                lcdPage = command & 0x07;
                lcdColumn = (lcdColumnHigh << 4) | lcdColumnLow;
                return;
            }

            if((command & 0xF0) == 0x10)
            {
                lcdColumnHigh = command & 0x0F;
                lcdColumn = (lcdColumnHigh << 4) | lcdColumnLow;
                return;
            }

            if((command & 0xF0) == 0x00)
            {
                lcdColumnLow = command & 0x0F;
                lcdColumn = (lcdColumnHigh << 4) | lcdColumnLow;
                return;
            }

            if(command == 0xA5)
            {
                lcdEntireDisplayOn = true;
                lcdTouched = true;
                return;
            }

            if(command == 0xA4)
            {
                lcdEntireDisplayOn = false;
                lcdTouched = true;
                return;
            }

            if(command == 0xAE || command == 0xAF)
            {
                lcdDisplayEnabled = command == 0xAF;
                lcdTouched = true;
            }
        }

        private byte ReadLcdDataBusLocked()
        {
            byte value = 0;
            for(var bit = 0; bit < lcdDataLines.Length; bit++)
            {
                var line = lcdDataLines[bit];
                var port = PortIndex(line.Port);
                if(port >= 0
                    && GetPinMode(gpioModer[port], line.Pin) == GpioModeOutput
                    && (gpioOdr[port] & (1U << line.Pin)) != 0)
                {
                    value |= (byte)(1U << bit);
                }
            }
            return value;
        }

        private bool ReadOutputPinLocked(GpioLine line, bool idleHigh)
        {
            var index = PortIndex(line.Port);
            if(index < 0 || GetPinMode(gpioModer[index], line.Pin) != GpioModeOutput)
            {
                return idleHigh;
            }

            return (gpioOdr[index] & (1U << line.Pin)) != 0;
        }

        public static UIBridge Current { get; private set; }

        private static int PortIndex(char port)
        {
            var normalized = char.ToUpperInvariant(port);
            if(normalized < 'A' || normalized > 'I')
            {
                return -1;
            }
            return normalized - 'A';
        }

        private static uint GetPinMode(uint moder, int pin)
        {
            return (moder >> (pin * 2)) & 0x3U;
        }

        private static uint SetPin(uint value, int pin, bool high)
        {
            var mask = 1U << pin;
            return high ? value | mask : value & ~mask;
        }

        private readonly object locker = new object();
        private readonly byte[] keyMatrix = new byte[KeyMatrixLength];
        private readonly byte[] lcdRam = new byte[LcdFramebufferSize];
        private readonly uint[] gpioModer = new uint[GpioPortCount];
        private readonly uint[] gpioPupdr = new uint[GpioPortCount];
        private readonly uint[] gpioOdr = new uint[GpioPortCount];
        private bool onKeyPressed;
        private bool lcdDirty;
        private bool poweredOff;
        private bool lcdSignalsInitialized;
        private bool lcdPreviousWrHigh;
        private bool lcdPreviousCsLow;
        private int lcdPage;
        private int lcdColumn;
        private int lcdColumnHigh;
        private int lcdColumnLow;
        private bool lcdTouched;
        private bool lcdDisplayEnabled;
        private bool lcdEntireDisplayOn;
        private uint keypadSampleCount;
        private uint lcdFrameCounter;

        private const uint GpioPinMask = 0x0000FFFFU;
        private const uint GpioModeOutput = 0x1U;

        private const int KeyRows = 7;
        private const int KeyColumns = 7;
        private const int KeyMatrixLength = KeyRows * KeyColumns;
        private const int LcdWidth = 192;
        private const int LcdFramebufferSize = LcdWidth * 8;
        private const int PeripheralSize = 0x1000;
        private const int GpioPortCount = 9;
        private const int PowerHoldPin = 14;

        private const long KeyMatrixOffset = 0x0000;
        private const long OnKeyOffset = 0x0031;
        private const long LcdDirtyOffset = 0x0040;
        private const long LcdCacheValidOffset = 0x0041;
        private const long PoweredOffOffset = 0x0042;
        private const long LcdFramebufferOffset = 0x0100;

        private const uint Magic = 0x55434d53; // "SMCU" little-endian.
        private const uint Version = 0x00020000;

        private enum Registers : long
        {
            Magic = 0x0048,
            Version = 0x004C,
            Command = 0x0050, // Reserved; firmware-state injection commands were removed in v2.
            KeypadSamples = 0x0054,
            LcdFramesCaptured = 0x0058,
        }

        private static readonly Dictionary<int, MatrixPosition> fxKeyToMatrix = BuildFxKeyMap();
        private static readonly GpioLine[] keyRowPins =
        {
            new GpioLine('A', 9),
            new GpioLine('A', 8),
            new GpioLine('A', 5),
            new GpioLine('C', 2),
            new GpioLine('C', 6),
            new GpioLine('C', 7),
            new GpioLine('C', 8),
        };
        private static readonly GpioLine[] keyColumnPins =
        {
            new GpioLine('C', 9),
            new GpioLine('C', 0),
            new GpioLine('C', 1),
            new GpioLine('B', 2),
            new GpioLine('B', 3),
            new GpioLine('C', 14),
            new GpioLine('C', 15),
        };
        private static readonly GpioLine KeyOnLine = new GpioLine('A', 15);
        private static readonly GpioLine LcdCsLine = new GpioLine('A', 10);
        private static readonly GpioLine LcdRstLine = new GpioLine('D', 2);
        private static readonly GpioLine LcdRsLine = new GpioLine('B', 13);
        private static readonly GpioLine LcdWrLine = new GpioLine('C', 3);
        private static readonly GpioLine[] lcdDataLines =
        {
            new GpioLine('C', 12),
            new GpioLine('C', 13),
            new GpioLine('B', 4),
            new GpioLine('B', 5),
            new GpioLine('B', 6),
            new GpioLine('B', 7),
            new GpioLine('B', 8),
            new GpioLine('B', 10),
        };

        private static Dictionary<int, MatrixPosition> BuildFxKeyMap()
        {
            var map = new Dictionary<int, MatrixPosition>();
            var physicalToFxKey = new[]
            {
                new[] { 0x05, 0x04, 0x03, 0x02, 0x01, 0x00, 0x64 },
                new[] { 0x15, 0x14, 0x13, 0x12, 0x11, 0x10, 0x63 },
                new[] { 0x25, 0x24, 0x23, 0x22, 0x21, 0x20, 0x62 },
                new[] { 0x35, 0x34, 0x33, 0x32, 0x31, 0x30, 0x61 },
                new[] { 0x45, 0x44, 0x43, 0x42, 0x41, 0x40, 0x60 },
                new[] { 0x46, 0x36, 0x26, 0x16, 0x06, 0x07, 0x17 },
                new[] { 0x27, 0x37, 0x47, 0x56, 0x55, 0x54, 0x53 },
            };

            for(var row = 0; row < physicalToFxKey.Length; row++)
            {
                for(var column = 0; column < physicalToFxKey[row].Length; column++)
                {
                    map[physicalToFxKey[row][column]] = new MatrixPosition(row, column);
                }
            }
            return map;
        }

        private struct MatrixPosition
        {
            public MatrixPosition(int row, int column)
            {
                Row = row;
                Column = column;
            }

            public readonly int Row;
            public readonly int Column;
        }

        private struct GpioLine
        {
            public GpioLine(char port, int pin)
            {
                Port = port;
                Pin = pin;
            }

            public readonly char Port;
            public readonly int Pin;
        }
    }

    public static class BoardSignalBus
    {
        public static event Action<char, int, bool> GpioInputChanged = delegate {};

        public static void PublishGpioInput(char port, int pin, bool high)
        {
            GpioInputChanged(char.ToUpperInvariant(port), pin, high);
        }
    }

    internal static class UIBridgeExtensions
    {
        public static byte GetByte(this uint value, int index)
        {
            return (byte)((value >> (index * 8)) & 0xff);
        }
    }
}
