// Standalone typed clock source and real ICAN peer for FDCAN regression.

using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CAN;
using Antmicro.Renode.Peripherals.STMCAL;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL.Tests
{
    public sealed class STM32U5_FDCANClockTestProvider :
        IDoubleWordPeripheral, IKnownSize, ISTM32U5FDCANClockProvider
    {
        public STM32U5_FDCANClockTestProvider(
            ulong kernelFrequency = 1000000,
            ulong apbFrequency = 4000000)
        {
            if(kernelFrequency == 0 || apbFrequency == 0)
                throw new ConstructionException("Initial FDCAN test clocks must be non-zero");
            this.kernelFrequency = kernelFrequency;
            this.apbFrequency = apbFrequency;
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset == 0) return (uint)kernelFrequency;
            if(offset == 4) return (uint)apbFrequency;
            return 0;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset == 0) SetKernelFrequency(value);
            else if(offset == 4) SetApbFrequency(value);
        }

        public void Reset() => Push();
        public long Size => 8;
        public ulong GetFDCANKernelClockFrequency() => kernelFrequency;
        public ulong GetFDCANApbClockFrequency() => apbFrequency;

        public void RegisterFDCANClockConsumer(
            ISTM32U5FDCANClockConsumer value)
        {
            if(value == null) throw new ArgumentNullException(nameof(value));
            if(consumer != null && !Object.ReferenceEquals(consumer, value))
                throw new ConstructionException("FDCAN test clock provider already has a physical consumer");
            consumer = value;
            Push();
        }

        public void SetKernelFrequency(ulong value)
        {
            kernelFrequency = value;
            Push();
        }

        public void SetApbFrequency(ulong value)
        {
            apbFrequency = value;
            Push();
        }

        public void SetFrequencies(ulong kernel, ulong apb)
        {
            kernelFrequency = kernel;
            apbFrequency = apb;
            Push();
        }

        public bool HasConsumer() => consumer != null;

        private void Push()
        {
            consumer?.UpdateFDCANClockFrequencies(kernelFrequency,
                apbFrequency);
        }

        private ulong kernelFrequency;
        private ulong apbFrequency;
        private ISTM32U5FDCANClockConsumer consumer;
    }

    public sealed class STM32U5_CANTestPeer : IDoubleWordPeripheral,
        IKnownSize, ICAN
    {
        public STM32U5_CANTestPeer(IMachine machine)
        {
            sendTimer = new LimitTimer(machine.ClockSource,
                frequency: 1000000, owner: this,
                localName: "fdcanTestPeerSend", limit: 1,
                direction: Direction.Ascending, enabled: false,
                workMode: WorkMode.OneShot, eventEnabled: true,
                autoUpdate: false);
            sendTimer.LimitReached += () =>
            {
                sendTimer.Enabled = false;
                sendTimer.ClearInterrupt();
                var frame = pendingFrame;
                pendingFrame = null;
                if(frame != null) FrameSent?.Invoke(frame);
            };
        }

        public event Action<CANMessageFrame> FrameSent;

        public void OnFrameReceived(CANMessageFrame message)
        {
            ReceivedCount++;
            lastIdentifier = message.Id;
            lastExtended = message.ExtendedFormat;
            lastRemote = message.RemoteFrame;
            lastFd = message.FDFormat;
            lastBrs = message.BitRateSwitch;
            lastData = new byte[message.Data.Length];
            Array.Copy(message.Data, lastData, message.Data.Length);
            receivedIdentifiers.Add(message.Id);
        }

        public void SendStandard(uint identifier, string hexadecimalData)
        {
            Send(identifier, hexadecimalData, false, false, false, false);
        }

        public void SendExtended(uint identifier, string hexadecimalData)
        {
            Send(identifier, hexadecimalData, true, false, false, false);
        }

        public void SendStandardFD(uint identifier, string hexadecimalData,
            bool bitRateSwitch = false)
        {
            Send(identifier, hexadecimalData, false, false, true,
                bitRateSwitch);
        }

        public void SendExtendedFD(uint identifier, string hexadecimalData,
            bool bitRateSwitch = false)
        {
            Send(identifier, hexadecimalData, true, false, true,
                bitRateSwitch);
        }

        public void SendRemote(uint identifier, bool extended = false)
        {
            Send(identifier, "", extended, true, false, false);
        }

        public uint GetLastIdentifier() => lastIdentifier;
        public bool GetLastExtended() => lastExtended;
        public bool GetLastRemote() => lastRemote;
        public bool GetLastFD() => lastFd;
        public bool GetLastBRS() => lastBrs;
        public int GetLastLength() => lastData.Length;
        public uint GetLastDataByte(int index) =>
            index >= 0 && index < lastData.Length ? lastData[index] : 0U;
        public ulong GetReceivedCount() => ReceivedCount;
        public uint GetReceivedIdentifier(int index) =>
            index >= 0 && index < receivedIdentifiers.Count
                ? receivedIdentifiers[index] : 0U;
        public ulong GetSentCount() => sentCount;
        public bool HasBusConnection() => FrameSent != null;

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case 0: return (uint)ReceivedCount;
            case 4: return lastIdentifier;
            case 8: return (uint)lastData.Length;
            default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value) { }

        public void Reset()
        {
            ReceivedCount = 0;
            sentCount = 0;
            lastIdentifier = 0;
            lastExtended = false;
            lastRemote = false;
            lastFd = false;
            lastBrs = false;
            lastData = new byte[0];
            receivedIdentifiers.Clear();
            pendingFrame = null;
            sendTimer.Enabled = false;
            sendTimer.ResetValue();
        }

        public long Size => 0x10;
        public ulong ReceivedCount { get; private set; }

        private void Send(uint identifier, string hexadecimalData,
            bool extended, bool remote, bool fd, bool brs)
        {
            var data = ParseHex(hexadecimalData);
            sentCount++;
            pendingFrame = CANMessageFrame.CreateWithExtendedId(
                extended ? identifier : identifier << 18,
                data, extended, remote, fd, brs);
            sendTimer.ResetValue();
            sendTimer.Enabled = true;
        }

        private static byte[] ParseHex(string value)
        {
            if(value == null) return new byte[0];
            value = value.Replace(" ", "").Replace("_", "");
            if(value.Length == 0) return new byte[0];
            if((value.Length & 1) != 0)
                throw new FormatException("CAN test data must contain complete hexadecimal bytes");
            var result = new byte[value.Length / 2];
            for(var i = 0; i < result.Length; i++)
                result[i] = Convert.ToByte(value.Substring(i * 2, 2), 16);
            return result;
        }

        private uint lastIdentifier;
        private bool lastExtended;
        private bool lastRemote;
        private bool lastFd;
        private bool lastBrs;
        private byte[] lastData = new byte[0];
        private readonly List<uint> receivedIdentifiers = new List<uint>();
        private ulong sentCount;
        private CANMessageFrame pendingFrame;
        private readonly LimitTimer sendTimer;
    }
}
