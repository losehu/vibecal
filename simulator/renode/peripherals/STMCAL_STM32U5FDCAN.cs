// STM32U575 FDCAN1 and its physically separate Message RAM.
//
// The integration constants, fixed 212-word Message RAM layout and register
// restrictions in this file follow RM0456 rev. 7 chapter 70 and the
// STM32U575 CMSIS device header.  The protocol-facing behavior follows the
// public Bosch M_CAN User's Manual revision 3.3.1.  Secure and Non-secure
// frontends share one physical controller and one physical 1-Kbyte RAM.
//
// Tx completion is driven by virtual fdcan_ker_ck cycles.  Classical CAN
// timing includes data-dependent ISO bit stuffing and CRC-15.  CAN-FD timing
// includes data-dependent dynamic stuffing, the four-bit stuff count field,
// and the six/seven fixed CRC-field stuff bits.  BRS moves ESI through the
// CRC sequence to the programmed data bit time.  No host wall clock or guest
// register/CPU patching is used.
//
// Renode's ICAN/CANHub API transfers completed frames and does not expose
// dominant/recessive samples, ACK, collision feedback, transceiver delay,
// oscillator tolerance or Bosch synthesis-private RTL.  Those boundaries
// are explicitly counted and keep IsCycleAccurate false; they are never
// silently reported as successful physical-layer simulation.

using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CAN;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public interface ISTM32U5FDCANClockConsumer
    {
        void UpdateFDCANClockFrequencies(ulong kernelClockFrequency,
            ulong apbClockFrequency);
    }

    public interface ISTM32U5FDCANClockProvider
    {
        ulong GetFDCANKernelClockFrequency();
        ulong GetFDCANApbClockFrequency();
        void RegisterFDCANClockConsumer(
            ISTM32U5FDCANClockConsumer consumer);
    }

    public sealed class STM32U5_FDCANMessageRAM : IBytePeripheral,
        IWordPeripheral, IDoubleWordPeripheral, IKnownSize, IGPIOReceiver
    {
        public STM32U5_FDCANMessageRAM(bool secureAlias = true,
            bool privilegedAccess = true, bool clockEnabled = true,
            bool secureOnly = false, bool privilegedOnly = false,
            STM32U5_FDCANMessageRAM sharedRam = null)
        {
            this.secureAlias = secureAlias;
            this.privilegedAccess = privilegedAccess;
            state = sharedRam == null
                ? new RAMState(clockEnabled, secureOnly, privilegedOnly)
                : sharedRam.state;
        }

        public byte ReadByte(long offset)
        {
            if(!CanAccess(offset, 1, false)) return 0;
            return state.Data[(int)offset];
        }

        public ushort ReadWord(long offset)
        {
            if(!CanAccess(offset, 2, false)) return 0;
            return (ushort)(state.Data[(int)offset]
                | (state.Data[(int)offset + 1] << 8));
        }

        public uint ReadDoubleWord(long offset)
        {
            if(!CanAccess(offset, 4, false)) return 0;
            return ReadDoubleWordRaw((int)offset);
        }

        public void WriteByte(long offset, byte value)
        {
            if(!CanAccess(offset, 1, true)) return;
            state.Data[(int)offset] = value;
        }

        public void WriteWord(long offset, ushort value)
        {
            if(!CanAccess(offset, 2, true)) return;
            state.Data[(int)offset] = (byte)value;
            state.Data[(int)offset + 1] = (byte)(value >> 8);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(!CanAccess(offset, 4, true)) return;
            WriteDoubleWordRaw((int)offset, value);
        }

        public void Reset()
        {
            // RM0456/Bosch explicitly require software to initialize Message
            // RAM after reset.  A peripheral reset therefore preserves bytes.
            state.ResetDiagnostics();
        }

        public void OnGPIO(int number, bool value)
        {
            switch(number)
            {
            case 0:
                state.ClockEnabled = value;
                break;
            case 1:
                state.ResetAsserted = value;
                break;
            case 2:
                state.SecureOnly = value;
                break;
            case 3:
                state.PrivilegedOnly = value;
                break;
            default:
                state.UnsupportedSignalCount++;
                break;
            }
        }

        public void SetClockEnabled(bool enabled) =>
            state.ClockEnabled = enabled;
        public void SetReset(bool asserted) => state.ResetAsserted = asserted;
        public void SetSecureOnly(bool enabled) => state.SecureOnly = enabled;
        public void SetPrivilegedOnly(bool enabled) =>
            state.PrivilegedOnly = enabled;

        public bool SecureAlias => secureAlias;
        public bool PrivilegedAccess => privilegedAccess;
        public bool GetClockEnabled() => state.ClockEnabled;
        public bool GetResetAsserted() => state.ResetAsserted;
        public bool GetSecureOnly() => state.SecureOnly;
        public bool GetPrivilegedOnly() => state.PrivilegedOnly;
        public ulong GetClockGatedAccessCount() =>
            state.ClockGatedAccessCount;
        public ulong GetSecurityViolationCount() =>
            state.SecurityViolationCount;
        public ulong GetPrivilegeViolationCount() =>
            state.PrivilegeViolationCount;
        public ulong GetOutOfRangeAccessCount() =>
            state.OutOfRangeAccessCount;
        public ulong GetUnsupportedSignalCount() =>
            state.UnsupportedSignalCount;
        public ulong GetResetPreservedByteCount() =>
            state.ResetPreservedByteCount;
        public bool ResetPreservesContents() => true;
        public bool IsPhysicalMessageRAM() => true;
        public long Size => MessageRAMSize;
        public ulong ExpectedNonSecureBase => 0x4000AC00UL;
        public ulong ExpectedSecureBase => 0x5000AC00UL;
        public uint AllocatedWords => 212U;
        public uint AllocatedBytes => UsedMessageRAMBytes;

        internal uint ReadDoubleWordRaw(int offset)
        {
            if(offset < 0 || offset + 4 > state.Data.Length)
            {
                state.InternalRangeFailureCount++;
                return 0;
            }
            return (uint)(state.Data[offset]
                | (state.Data[offset + 1] << 8)
                | (state.Data[offset + 2] << 16)
                | (state.Data[offset + 3] << 24));
        }

        internal void WriteDoubleWordRaw(int offset, uint value)
        {
            if(offset < 0 || offset + 4 > state.Data.Length)
            {
                state.InternalRangeFailureCount++;
                return;
            }
            state.Data[offset] = (byte)value;
            state.Data[offset + 1] = (byte)(value >> 8);
            state.Data[offset + 2] = (byte)(value >> 16);
            state.Data[offset + 3] = (byte)(value >> 24);
        }

        internal byte[] ReadBytesRaw(int offset, int count)
        {
            if(offset < 0 || count < 0 || offset + count > state.Data.Length)
            {
                state.InternalRangeFailureCount++;
                return new byte[0];
            }
            var result = new byte[count];
            Array.Copy(state.Data, offset, result, 0, count);
            return result;
        }

        internal void WriteBytesRaw(int offset, byte[] data, int count)
        {
            if(data == null || offset < 0 || count < 0
                || count > data.Length || offset + count > state.Data.Length)
            {
                state.InternalRangeFailureCount++;
                return;
            }
            Array.Copy(data, 0, state.Data, offset, count);
        }

        private bool CanAccess(long offset, int width, bool write)
        {
            if(offset < 0 || offset + width > MessageRAMSize)
            {
                state.OutOfRangeAccessCount++;
                return false;
            }
            if(!state.ClockEnabled || state.ResetAsserted)
            {
                state.ClockGatedAccessCount++;
                return false;
            }
            if(state.SecureOnly && !secureAlias)
            {
                state.SecurityViolationCount++;
                return false;
            }
            if(state.PrivilegedOnly && !privilegedAccess)
            {
                state.PrivilegeViolationCount++;
                return false;
            }
            return true;
        }

        private sealed class RAMState
        {
            public RAMState(bool clockEnabled, bool secureOnly,
                bool privilegedOnly)
            {
                ClockEnabled = clockEnabled;
                SecureOnly = secureOnly;
                PrivilegedOnly = privilegedOnly;
                Data = new byte[MessageRAMSize];
            }

            public void ResetDiagnostics()
            {
                var nonzero = 0UL;
                foreach(var value in Data)
                {
                    if(value != 0) nonzero++;
                }
                ResetPreservedByteCount += nonzero;
            }

            public readonly byte[] Data;
            public bool ClockEnabled;
            public bool ResetAsserted;
            public bool SecureOnly;
            public bool PrivilegedOnly;
            public ulong ClockGatedAccessCount;
            public ulong SecurityViolationCount;
            public ulong PrivilegeViolationCount;
            public ulong OutOfRangeAccessCount;
            public ulong InternalRangeFailureCount;
            public ulong UnsupportedSignalCount;
            public ulong ResetPreservedByteCount;
        }

        private readonly RAMState state;
        private readonly bool secureAlias;
        private readonly bool privilegedAccess;
        private const int MessageRAMSize = 0x400;
        private const uint UsedMessageRAMBytes = 0x350;
    }

    public sealed class STM32U5_FDCAN1 : IDoubleWordPeripheral, IKnownSize,
        IGPIOReceiver, ICAN, ISTM32U5FDCANClockConsumer
    {
        public STM32U5_FDCAN1(IMachine machine,
            STM32U5_FDCANMessageRAM messageRam = null,
            bool secureAlias = true, bool privilegedAccess = true,
            ulong kernelClockFrequency = 48000000,
            ulong apbClockFrequency = 160000000,
            bool clockEnabled = false, bool secureOnly = false,
            bool privilegedOnly = false,
            STM32U5_FDCAN1 sharedFdcan1 = null,
            ISTM32U5FDCANClockProvider clockProvider = null)
        {
            if(machine == null) throw new ArgumentNullException(nameof(machine));
            this.secureAlias = secureAlias;
            this.privilegedAccess = privilegedAccess;
            if(sharedFdcan1 != null)
            {
                if(clockProvider != null)
                {
                    throw new ConstructionException("Only the physical FDCAN1 may register a clock provider");
                }
                state = sharedFdcan1.state;
                return;
            }
            if(messageRam == null)
            {
                throw new ConstructionException("STM32U575 FDCAN1 requires its physical FDCAN Message RAM");
            }
            if(clockProvider != null)
            {
                kernelClockFrequency =
                    clockProvider.GetFDCANKernelClockFrequency();
                apbClockFrequency = clockProvider.GetFDCANApbClockFrequency();
            }
            if(kernelClockFrequency == 0 || apbClockFrequency == 0)
            {
                throw new ConstructionException("Initial FDCAN clocks must be non-zero");
            }
            state = new PhysicalState(machine, this, messageRam,
                kernelClockFrequency, apbClockFrequency, clockEnabled,
                secureOnly, privilegedOnly);
            if(clockProvider != null)
            {
                clockProvider.RegisterFDCANClockConsumer(this);
            }
        }

        public uint ReadDoubleWord(long offset) =>
            state.Read(offset, secureAlias, privilegedAccess);
        public void WriteDoubleWord(long offset, uint value) =>
            state.Write(offset, value, secureAlias, privilegedAccess);
        public void Reset() => state.Reset();
        public void OnFrameReceived(CANMessageFrame message) =>
            state.OnFrameReceived(message);

        public event Action<CANMessageFrame> FrameSent
        {
            add { state.FrameSent += value; }
            remove { state.FrameSent -= value; }
        }

        public void OnGPIO(int number, bool value)
        {
            switch(number)
            {
            case ClockEnableInputValue:
                state.SetClockEnabled(value);
                break;
            case ResetInputValue:
                state.SetReset(value);
                break;
            case SecureAttributionInputValue:
                state.SetSecureOnly(value);
                break;
            case PrivilegedAttributionInputValue:
                state.SetPrivilegedOnly(value);
                break;
            default:
                state.UnsupportedSignalCount++;
                break;
            }
        }

        void ISTM32U5FDCANClockConsumer.UpdateFDCANClockFrequencies(
            ulong kernelClockFrequency, ulong apbClockFrequency) =>
            state.UpdateClockFrequencies(kernelClockFrequency,
                apbClockFrequency);

        public void SetClockEnabled(bool enabled) =>
            state.SetClockEnabled(enabled);
        public void SetReset(bool asserted) => state.SetReset(asserted);
        public void SetSecureOnly(bool enabled) => state.SetSecureOnly(enabled);
        public void SetPrivilegedOnly(bool enabled) =>
            state.SetPrivilegedOnly(enabled);
        public void SetClockFrequencies(ulong kernel, ulong apb) =>
            state.UpdateClockFrequencies(kernel, apb);

        public GPIO Int0 => state.Int0;
        public GPIO Int1 => state.Int1;
        public GPIO SecurityIllegalAccess => state.SecurityIllegalAccess;
        public long Size => RegisterWindowSize;
        public bool SecureAlias => secureAlias;
        public bool PrivilegedAccess => privilegedAccess;
        public int ClockEnableInput => ClockEnableInputValue;
        public int ResetInput => ResetInputValue;
        public int SecureAttributionInput => SecureAttributionInputValue;
        public int PrivilegedAttributionInput =>
            PrivilegedAttributionInputValue;
        public uint ProductionInterrupt0 => 39U;
        public uint ProductionInterrupt1 => 40U;
        public ulong ExpectedNonSecureBase => 0x4000A400UL;
        public ulong ExpectedSecureBase => 0x5000A400UL;
        public ulong ExpectedMessageRAMNonSecureBase => 0x4000AC00UL;
        public ulong ExpectedMessageRAMSecureBase => 0x5000AC00UL;
        public long RccResetOffset => 0x78;
        public uint RccResetMask => 1U << 9;
        public long RccEnableOffset => 0xA0;
        public uint RccEnableMask => 1U << 9;
        public long RccSleepEnableOffset => 0xC8;
        public uint RccSleepEnableMask => 1U << 9;
        public long RccClockSelectOffset => 0xE0;
        public uint RccClockSelectMask => 3U << 24;
        public uint GtzcConfigurationRegister => 1U;
        public uint GtzcAttributionBit => 18U;

        public bool GetClockEnabled() => state.ClockEnabled;
        public bool GetResetAsserted() => state.ResetAsserted;
        public bool GetSecureOnly() => state.SecureOnly;
        public bool GetPrivilegedOnly() => state.PrivilegedOnly;
        public ulong GetKernelClockFrequency() => state.KernelFrequency;
        public ulong GetApbClockFrequency() => state.ApbFrequency;
        public ulong GetNominalKernelCyclesPerBit() =>
            state.GetNominalKernelCyclesPerBit();
        public ulong GetDataKernelCyclesPerBit() =>
            state.GetDataKernelCyclesPerBit();
        public ulong GetScheduledTxKernelCycles() =>
            state.GetScheduledTxKernelCycles();
        public ulong GetRemainingTxKernelCycles() =>
            state.GetRemainingTxKernelCycles();
        public ulong GetLastFrameNominalBits() =>
            state.LastFrameNominalBits;
        public ulong GetLastFrameDataBits() => state.LastFrameDataBits;
        public ulong GetLastDynamicStuffBits() =>
            state.LastDynamicStuffBits;
        public ulong GetLastFixedStuffBits() => state.LastFixedStuffBits;
        public int GetActiveTxBuffer() => state.ActiveTxBuffer;
        public bool IsTransmissionBusy() => state.TransmissionBusy;
        public ulong GetCompletedTxCount() => state.CompletedTxCount;
        public ulong GetReceivedFrameCount() => state.ReceivedFrameCount;
        public ulong GetRejectedFrameCount() => state.RejectedFrameCount;
        public ulong GetFilterMatchCount() => state.FilterMatchCount;
        public ulong GetRxFIFOOverwriteCount() =>
            state.RxFIFOOverwriteCount;
        public ulong GetRxFIFOBlockingDropCount() =>
            state.RxFIFOBlockingDropCount;
        public ulong GetTxPaddedCcByteCount() => state.TxPaddedCcByteCount;
        public ulong GetRxDiscardedFdByteCount() =>
            state.RxDiscardedFdByteCount;
        public ulong GetCancelledTxCount() => state.CancelledTxCount;
        public ulong GetInternalArbitrationCount() =>
            state.InternalArbitrationCount;
        public ulong GetCANHubWireFeedbackUnavailableCount() =>
            state.CANHubWireFeedbackUnavailableCount;
        public ulong GetClockGatedAccessCount() =>
            state.ClockGatedAccessCount;
        public ulong GetSecurityViolationCount() =>
            state.SecurityViolationCount;
        public ulong GetPrivilegeViolationCount() =>
            state.PrivilegeViolationCount;
        public ulong GetConfigurationProtectedWriteCount() =>
            state.ConfigurationProtectedWriteCount;
        public ulong GetReservedBitWriteCount() =>
            state.ReservedBitWriteCount;
        public ulong GetUnsupportedRegisterAccessCount() =>
            state.UnsupportedRegisterAccessCount;
        public ulong GetMessageRAMWatchdogApproximationCount() =>
            state.MessageRAMWatchdogApproximationCount;
        public ulong GetNonIsoTimingApproximationCount() =>
            state.NonIsoTimingApproximationCount;
        public ulong GetExternalTimerModeRejectCount() =>
            state.ExternalTimerModeRejectCount;
        public ulong GetInvalidFdFrameCount() => state.InvalidFdFrameCount;
        public ulong GetProtocolErrorCount() => state.ProtocolErrorCount;
        public ulong GetInactiveBusFrameCount() =>
            state.InactiveBusFrameCount;
        public uint GetTransmitErrorCounter() => (uint)state.TransmitErrors;
        public uint GetReceiveErrorCounter() => (uint)state.ReceiveErrors;

        public bool RejectElectricalLayerRequest() =>
            state.RejectElectricalLayerRequest();
        public bool RejectOscillatorToleranceRequest() =>
            state.RejectOscillatorToleranceRequest();
        public bool RejectMultiNodeBitArbitrationRequest() =>
            state.RejectMultiNodeBitArbitrationRequest();
        public bool RejectBoschPrivateRtlRequest() =>
            state.RejectBoschPrivateRtlRequest();
        public ulong GetElectricalLayerRejectCount() =>
            state.ElectricalLayerRejectCount;
        public ulong GetOscillatorToleranceRejectCount() =>
            state.OscillatorToleranceRejectCount;
        public ulong GetMultiNodeBitArbitrationRejectCount() =>
            state.MultiNodeBitArbitrationRejectCount;
        public ulong GetBoschPrivateRtlRejectCount() =>
            state.BoschPrivateRtlRejectCount;

        public bool UsesRenodeCANBusInterface() => true;
        public bool UsesVirtualKernelClock() => true;
        public bool IsPublicDigitalFrameTimingCycleAccurate() => true;
        public bool IsCycleAccurate() => false;
        public string GetFidelityStatus() =>
            "behavioral-partial: exact STM32U575 register/layout/filter/FIFO/IRQ and virtual kernel-clock digital frame timing; CANHub lacks sampled-wire arbitration, ACK, analog transceiver, oscillator tolerance and Bosch private RTL";
        public string GetMessageRAMLayout() =>
            "fixed U575: SID 0x000/28, XID 0x070/8, RXF0 0x0B0/3x72, RXF1 0x188/3x72, TXE 0x260/3x8, TXB 0x278/3x72, used 0x350 of 0x400";
        public string GetU575FdPayloadRule() =>
            "DLC 9..15 keeps the wire length, transmits only bytes 0..7 from Message RAM then pads 0xCC; receive stores only bytes 0..7 and discards the remainder";
        public string GetTimingBoundary() =>
            "virtual fdcan_ker_ck cycles include public ISO classical/FD stuffing and nominal/data/BRS timing; physical sampled-wire feedback is explicit partial";

        private sealed class PhysicalState
        {
            public PhysicalState(IMachine machine, IPeripheral owner,
                STM32U5_FDCANMessageRAM messageRam,
                ulong kernelFrequency, ulong apbFrequency,
                bool clockEnabled, bool secureOnly, bool privilegedOnly)
            {
                this.machine = machine;
                this.owner = owner;
                this.messageRam = messageRam;
                KernelFrequency = kernelFrequency;
                ApbFrequency = apbFrequency;
                ClockEnabled = clockEnabled;
                SecureOnly = secureOnly;
                PrivilegedOnly = privilegedOnly;
                Int0 = new GPIO();
                Int1 = new GPIO();
                SecurityIllegalAccess = new GPIO();
                txOperation = new KernelOperation(this, machine, owner,
                    "fdcan1Tx", CompleteTransmission);
                timestampCounter = new LimitTimer(machine.ClockSource,
                    frequency: 1, owner: owner,
                    localName: "fdcan1Timestamp", limit: UInt16.MaxValue,
                    direction: Direction.Ascending, enabled: false,
                    workMode: WorkMode.Periodic, eventEnabled: true,
                    autoUpdate: false);
                timestampCounter.LimitReached += () =>
                {
                    lock(sync)
                    {
                        ir |= InterruptTimestampWraparound;
                        UpdateInterrupts();
                    }
                };
                timeoutCounter = new LimitTimer(machine.ClockSource,
                    frequency: 1, owner: owner,
                    localName: "fdcan1Timeout", limit: UInt16.MaxValue,
                    direction: Direction.Descending, enabled: false,
                    workMode: WorkMode.OneShot, eventEnabled: true,
                    autoUpdate: false);
                timeoutCounter.LimitReached += () =>
                {
                    lock(sync)
                    {
                        ir |= InterruptTimeoutOccurred;
                        timeoutCounter.Enabled = false;
                        UpdateInterrupts();
                    }
                };
                Reset();
            }

            public event Action<CANMessageFrame> FrameSent;

            public uint Read(long offset, bool secure, bool privileged)
            {
                lock(sync)
                {
                    if(!CanAccess(secure, privileged)) return 0;
                    switch(offset)
                    {
                    case 0x000: return CoreReleaseReset;
                    case 0x004: return EndianReset;
                    case 0x00C: return dbtp;
                    case 0x010: return test | 0x80U;
                    case 0x014: return rwd;
                    case 0x018: return cccr;
                    case 0x01C: return nbtp;
                    case 0x020: return tscc;
                    case 0x024: return ReadTimestamp();
                    case 0x028: return tocc;
                    case 0x02C: return (uint)timeoutCounter.Value & 0xFFFFU;
                    case 0x040: return ReadErrorCounter();
                    case 0x044: return ReadProtocolStatus();
                    case 0x048: return tdcr;
                    case 0x050: return ir;
                    case 0x054: return ie;
                    case 0x058: return ils;
                    case 0x05C: return ile;
                    case 0x080: return rxgfc;
                    case 0x084: return xidam;
                    case 0x088: return hpms;
                    case 0x090: return BuildRxFIFOStatus(0);
                    case 0x094: return 0;
                    case 0x098: return BuildRxFIFOStatus(1);
                    case 0x09C: return 0;
                    case 0x0C0: return txbc;
                    case 0x0C4: return BuildTxFIFOStatus();
                    case 0x0C8: return txbrp;
                    case 0x0CC: return 0;
                    case 0x0D0: return 0;
                    case 0x0D4: return txbto;
                    case 0x0D8: return txbcf;
                    case 0x0DC: return txbtie;
                    case 0x0E0: return txbcie;
                    case 0x0E4: return BuildTxEventFIFOStatus();
                    case 0x0E8: return 0;
                    case 0x100: return ckdiv;
                    // These CMSIS component-identification locations are not
                    // specified in RM0456.  They are RAZ and explicitly
                    // counted instead of inventing silicon values.
                    case 0x304:
                    case 0x3F0:
                    case 0x3F4:
                    case 0x3F8:
                    case 0x3FC:
                        ComponentIdentificationGapCount++;
                        return 0;
                    default:
                        AccessReservedAddress();
                        return 0;
                    }
                }
            }

            public void Write(long offset, uint value, bool secure,
                bool privileged)
            {
                lock(sync)
                {
                    if(!CanAccess(secure, privileged)) return;
                    switch(offset)
                    {
                    case 0x00C:
                        WriteProtectedRegister(ref dbtp, value,
                            DataBitTimingMask);
                        UpdateTimerConfiguration();
                        break;
                    case 0x010:
                        CountReservedBits(value, TestMask);
                        if((cccr & CccrTest) != 0 && ConfigChangeEnabled)
                        {
                            test = value & TestWritableMask;
                        }
                        else ConfigurationProtectedWriteCount++;
                        break;
                    case 0x014:
                        CountReservedBits(value, RamWatchdogConfigMask);
                        if(ConfigChangeEnabled)
                        {
                            rwd = value & 0xFFU;
                            if((rwd & 0xFFU) != 0)
                                MessageRAMWatchdogApproximationCount++;
                        }
                        else ConfigurationProtectedWriteCount++;
                        break;
                    case 0x018:
                        WriteControl(value);
                        break;
                    case 0x01C:
                        WriteProtectedRegister(ref nbtp, value,
                            NominalBitTimingMask);
                        UpdateTimerConfiguration();
                        break;
                    case 0x020:
                        WriteProtectedRegister(ref tscc, value,
                            TimestampConfigMask);
                        UpdateTimerConfiguration();
                        break;
                    case 0x024:
                        CountReservedBits(value, 0xFFFFU);
                        if((tscc & 3U) == 1U) timestampCounter.ResetValue();
                        break;
                    case 0x028:
                        WriteProtectedRegister(ref tocc, value,
                            TimeoutConfigMask);
                        UpdateTimerConfiguration();
                        break;
                    case 0x02C:
                        CountReservedBits(value, 0xFFFFU);
                        if(((tocc >> 1) & 3U) == 0)
                        {
                            ReloadTimeoutCounter();
                        }
                        break;
                    case 0x048:
                        WriteProtectedRegister(ref tdcr, value,
                            TransmitterDelayMask);
                        break;
                    case 0x050:
                        CountReservedBits(value, InterruptMask);
                        ir &= ~(value & InterruptMask);
                        UpdateInterrupts();
                        break;
                    case 0x054:
                        CountReservedBits(value, InterruptMask);
                        ie = value & InterruptMask;
                        UpdateInterrupts();
                        break;
                    case 0x058:
                        CountReservedBits(value, InterruptLineSelectMask);
                        ils = value & InterruptLineSelectMask;
                        UpdateInterrupts();
                        break;
                    case 0x05C:
                        CountReservedBits(value, InterruptLineEnableMask);
                        ile = value & InterruptLineEnableMask;
                        UpdateInterrupts();
                        break;
                    case 0x080:
                        WriteProtectedRegister(ref rxgfc, value,
                            GlobalFilterMask);
                        break;
                    case 0x084:
                        WriteProtectedRegister(ref xidam, value,
                            ExtendedIdMask);
                        break;
                    case 0x094:
                        CountReservedBits(value, 0x7U);
                        AcknowledgeRxFIFO(0, (int)(value & 7U));
                        break;
                    case 0x09C:
                        CountReservedBits(value, 0x7U);
                        AcknowledgeRxFIFO(1, (int)(value & 7U));
                        break;
                    case 0x0C0:
                        WriteProtectedRegister(ref txbc, value,
                            TxBufferConfigurationMask);
                        break;
                    case 0x0CC:
                        CountReservedBits(value, TxBufferMask);
                        if(!ConfigChangeEnabled)
                            AddTransmissionRequests(value & TxBufferMask);
                        else ConfigurationProtectedWriteCount++;
                        break;
                    case 0x0D0:
                        CountReservedBits(value, TxBufferMask);
                        if(!ConfigChangeEnabled)
                            CancelTransmissionRequests(value & TxBufferMask);
                        else ConfigurationProtectedWriteCount++;
                        break;
                    case 0x0DC:
                        CountReservedBits(value, TxBufferMask);
                        txbtie = value & TxBufferMask;
                        break;
                    case 0x0E0:
                        CountReservedBits(value, TxBufferMask);
                        txbcie = value & TxBufferMask;
                        break;
                    case 0x0E8:
                        CountReservedBits(value, 0x3U);
                        AcknowledgeTxEventFIFO((int)(value & 3U));
                        break;
                    case 0x100:
                        CountReservedBits(value, ClockDividerMask);
                        if((cccr & CccrCce) != 0)
                        {
                            ckdiv = value & ClockDividerMask;
                            UpdateTimerConfiguration();
                        }
                        else ConfigurationProtectedWriteCount++;
                        break;
                    case 0x000:
                    case 0x004:
                    case 0x040:
                    case 0x044:
                    case 0x088:
                    case 0x090:
                    case 0x098:
                    case 0x0C4:
                    case 0x0C8:
                    case 0x0D4:
                    case 0x0D8:
                    case 0x0E4:
                        ReadOnlyWriteCount++;
                        break;
                    case 0x304:
                    case 0x3F0:
                    case 0x3F4:
                    case 0x3F8:
                    case 0x3FC:
                        ComponentIdentificationGapCount++;
                        break;
                    default:
                        AccessReservedAddress();
                        break;
                    }
                }
            }

            public void Reset()
            {
                lock(sync)
                {
                    txOperation.Cancel();
                    timestampCounter.Enabled = false;
                    timeoutCounter.Enabled = false;
                    timestampCounter.ResetValue();
                    timeoutCounter.ResetValue();
                    dbtp = DataBitTimingReset;
                    test = 0;
                    rwd = 0;
                    cccr = CccrInit;
                    nbtp = NominalBitTimingReset;
                    tscc = 0;
                    tocc = TimeoutConfigReset;
                    tdcr = 0;
                    ir = 0;
                    ie = 0;
                    ils = 0;
                    ile = 0;
                    rxgfc = 0;
                    xidam = ExtendedIdMask;
                    hpms = 0;
                    txbc = 0;
                    txbrp = 0;
                    txbto = 0;
                    txbcf = 0;
                    txbtie = 0;
                    txbcie = 0;
                    ckdiv = 0;
                    txCancelPending = 0;
                    txFifoGetIndex = 0;
                    txFifoPutIndex = 0;
                    txEventFill = 0;
                    txEventGetIndex = 0;
                    txEventPutIndex = 0;
                    for(var i = 0; i < 2; i++)
                    {
                        rxFill[i] = 0;
                        rxGetIndex[i] = 0;
                        rxPutIndex[i] = 0;
                    }
                    activeTxBuffer = -1;
                    activeTxFrame = null;
                    scheduledTxCycles = 0;
                    lastErrorCode = 7;
                    dataLastErrorCode = 7;
                    receiveErrors = 0;
                    transmitErrors = 0;
                    errorLogCounter = 0;
                    protocolException = false;
                    receivedFd = false;
                    receivedBrs = false;
                    receivedEsi = false;
                    CompletedTxCount = 0;
                    ReceivedFrameCount = 0;
                    RejectedFrameCount = 0;
                    FilterMatchCount = 0;
                    RxFIFOOverwriteCount = 0;
                    RxFIFOBlockingDropCount = 0;
                    TxPaddedCcByteCount = 0;
                    RxDiscardedFdByteCount = 0;
                    CancelledTxCount = 0;
                    InternalArbitrationCount = 0;
                    CANHubWireFeedbackUnavailableCount = 0;
                    ClockGatedAccessCount = 0;
                    SecurityViolationCount = 0;
                    PrivilegeViolationCount = 0;
                    ConfigurationProtectedWriteCount = 0;
                    ReservedBitWriteCount = 0;
                    UnsupportedRegisterAccessCount = 0;
                    ReadOnlyWriteCount = 0;
                    MessageRAMWatchdogApproximationCount = 0;
                    NonIsoTimingApproximationCount = 0;
                    ExternalTimerModeRejectCount = 0;
                    InvalidFdFrameCount = 0;
                    ProtocolErrorCount = 0;
                    ComponentIdentificationGapCount = 0;
                    UnsupportedSignalCount = 0;
                    ElectricalLayerRejectCount = 0;
                    OscillatorToleranceRejectCount = 0;
                    MultiNodeBitArbitrationRejectCount = 0;
                    BoschPrivateRtlRejectCount = 0;
                    LastFrameNominalBits = 0;
                    LastFrameDataBits = 0;
                    LastDynamicStuffBits = 0;
                    LastFixedStuffBits = 0;
                    messageRam.SetReset(ResetAsserted);
                    messageRam.SetClockEnabled(ClockEnabled);
                    UpdateTimerConfiguration();
                    UpdateInterrupts();
                }
            }

            public void OnFrameReceived(CANMessageFrame message)
            {
                lock(sync)
                {
                    if(!ClockEnabled || ResetAsserted
                        || KernelFrequency == 0
                        || (cccr & (CccrInit | CccrCce)) != 0)
                    {
                        InactiveBusFrameCount++;
                        return;
                    }
                    if(message.FDFormat && (cccr & CccrFdoe) == 0)
                    {
                        InvalidFdFrameCount++;
                        RegisterProtocolError(message.BitRateSwitch, 2U);
                        return;
                    }
                    if(message.FDFormat && !IsValidFdLength(message.Data.Length))
                    {
                        InvalidFdFrameCount++;
                        RegisterProtocolError(message.BitRateSwitch, 2U);
                        return;
                    }
                    if(!message.FDFormat && message.Data.Length > 8)
                    {
                        RegisterProtocolError(false, 2U);
                        return;
                    }

                    ReceivedFrameCount++;
                    lastErrorCode = 0;
                    if(message.FDFormat && message.BitRateSwitch)
                        dataLastErrorCode = 0;
                    if(message.FDFormat)
                    {
                        receivedFd = true;
                        receivedBrs = message.BitRateSwitch;
                        // CANMessageFrame currently has no ESI property.
                        receivedEsi = false;
                    }

                    if(message.RemoteFrame)
                    {
                        var reject = message.ExtendedFormat
                            ? (rxgfc & 1U) != 0
                            : (rxgfc & 2U) != 0;
                        if(reject)
                        {
                            RejectedFrameCount++;
                            return;
                        }
                    }

                    var result = FindFilter(message);
                    if(!result.Matched)
                    {
                        var mode = message.ExtendedFormat
                            ? (int)((rxgfc >> 2) & 3U)
                            : (int)((rxgfc >> 4) & 3U);
                        if(mode >= 2)
                        {
                            RejectedFrameCount++;
                            return;
                        }
                        StoreReceivedMessage(message, mode, 0x7F, true,
                            false, message.ExtendedFormat);
                        return;
                    }

                    FilterMatchCount++;
                    switch(result.Configuration)
                    {
                    case 1:
                        StoreReceivedMessage(message, 0, result.Index,
                            false, false, message.ExtendedFormat);
                        break;
                    case 2:
                        StoreReceivedMessage(message, 1, result.Index,
                            false, false, message.ExtendedFormat);
                        break;
                    case 3:
                        RejectedFrameCount++;
                        break;
                    case 4:
                        SetHighPriorityStatus(result.Index, 0, 0,
                            message.ExtendedFormat);
                        break;
                    case 5:
                        StoreReceivedMessage(message, 0, result.Index,
                            false, true, message.ExtendedFormat);
                        break;
                    case 6:
                        StoreReceivedMessage(message, 1, result.Index,
                            false, true, message.ExtendedFormat);
                        break;
                    default:
                        RejectedFrameCount++;
                        break;
                    }
                }
            }

            public void SetClockEnabled(bool enabled)
            {
                lock(sync)
                {
                    ClockEnabled = enabled;
                    messageRam.SetClockEnabled(enabled);
                    UpdateTimerConfiguration();
                    txOperation.UpdateRunnable();
                    if(enabled) StartNextTransmission();
                }
            }

            public void SetReset(bool asserted)
            {
                lock(sync)
                {
                    if(asserted && !ResetAsserted)
                    {
                        ResetAsserted = true;
                        Reset();
                    }
                    else ResetAsserted = asserted;
                    messageRam.SetReset(asserted);
                    txOperation.UpdateRunnable();
                    UpdateTimerConfiguration();
                }
            }

            public void SetSecureOnly(bool enabled)
            {
                lock(sync)
                {
                    SecureOnly = enabled;
                    messageRam.SetSecureOnly(enabled);
                }
            }

            public void SetPrivilegedOnly(bool enabled)
            {
                lock(sync)
                {
                    PrivilegedOnly = enabled;
                    messageRam.SetPrivilegedOnly(enabled);
                }
            }

            public void UpdateClockFrequencies(ulong kernel, ulong apb)
            {
                lock(sync)
                {
                    KernelFrequency = kernel;
                    ApbFrequency = apb;
                    if(kernel != 0) txOperation.UpdateFrequency(kernel);
                    txOperation.UpdateRunnable();
                    UpdateTimerConfiguration();
                    if(kernel != 0) StartNextTransmission();
                }
            }

            public bool RejectElectricalLayerRequest()
            {
                ElectricalLayerRejectCount++;
                return false;
            }

            public bool RejectOscillatorToleranceRequest()
            {
                OscillatorToleranceRejectCount++;
                return false;
            }

            public bool RejectMultiNodeBitArbitrationRequest()
            {
                MultiNodeBitArbitrationRejectCount++;
                return false;
            }

            public bool RejectBoschPrivateRtlRequest()
            {
                BoschPrivateRtlRejectCount++;
                return false;
            }

            public ulong GetNominalKernelCyclesPerBit()
            {
                var divider = GetInputDivider();
                var prescaler = ((nbtp >> 16) & 0x1FFU) + 1U;
                var segment1 = ((nbtp >> 8) & 0xFFU) + 1U;
                var segment2 = (nbtp & 0x7FU) + 1U;
                return divider * prescaler * (1UL + segment1 + segment2);
            }

            public ulong GetDataKernelCyclesPerBit()
            {
                var divider = GetInputDivider();
                var prescaler = ((dbtp >> 16) & 0x1FU) + 1U;
                var segment1 = ((dbtp >> 8) & 0x1FU) + 1U;
                var segment2 = ((dbtp >> 4) & 0xFU) + 1U;
                return divider * prescaler * (1UL + segment1 + segment2);
            }

            public ulong GetScheduledTxKernelCycles() => scheduledTxCycles;
            public ulong GetRemainingTxKernelCycles() => txOperation.Remaining;
            public bool TransmissionBusy => txOperation.Busy;
            public int ActiveTxBuffer => activeTxBuffer;

            private bool CanAccess(bool secure, bool privileged)
            {
                if(!ClockEnabled || ResetAsserted || ApbFrequency == 0)
                {
                    ClockGatedAccessCount++;
                    return false;
                }
                if(SecureOnly && !secure)
                {
                    SecurityViolationCount++;
                    SecurityIllegalAccess.Blink();
                    return false;
                }
                if(PrivilegedOnly && !privileged)
                {
                    PrivilegeViolationCount++;
                    SecurityIllegalAccess.Blink();
                    return false;
                }
                return true;
            }

            private bool ConfigChangeEnabled =>
                (cccr & (CccrInit | CccrCce))
                    == (CccrInit | CccrCce);

            private void WriteProtectedRegister(ref uint register,
                uint value, uint mask)
            {
                CountReservedBits(value, mask);
                if(ConfigChangeEnabled) register = value & mask;
                else ConfigurationProtectedWriteCount++;
            }

            private void WriteControl(uint value)
            {
                CountReservedBits(value, CccrMask);
                var old = cccr;
                var oldInit = (old & CccrInit) != 0;
                var oldConfig = (old & (CccrInit | CccrCce))
                    == (CccrInit | CccrCce);
                var next = old;

                if(oldConfig)
                {
                    next = (next & ~CccrProtectedMask)
                        | (value & CccrProtectedMask);
                }
                else if(((old ^ value) & CccrProtectedMask) != 0)
                    ConfigurationProtectedWriteCount++;

                if(oldInit)
                {
                    var requestedCce = value & CccrCce;
                    var wasCce = next & CccrCce;
                    next = (next & ~CccrCce) | requestedCce;
                    if(wasCce == 0 && requestedCce != 0)
                        ResetMessageHandlersOnCce();
                }
                else if(((old ^ value) & CccrCce) != 0)
                    ConfigurationProtectedWriteCount++;

                next = (next & ~CccrInit) | (value & CccrInit);
                if((value & CccrCsr) != 0)
                {
                    next |= CccrCsr | CccrCsa | CccrInit;
                }
                else next &= ~(CccrCsr | CccrCsa);

                if((next & CccrInit) == 0)
                {
                    next &= ~CccrCce;
                }
                if((next & CccrTest) == 0) test = 0;
                cccr = next & CccrMask;

                UpdateTimerConfiguration();
                if((cccr & (CccrInit | CccrCce)) == 0)
                    StartNextTransmission();
            }

            private void ResetMessageHandlersOnCce()
            {
                txOperation.Cancel();
                activeTxBuffer = -1;
                activeTxFrame = null;
                hpms = 0;
                txbrp = 0;
                txbto = 0;
                txbcf = 0;
                txCancelPending = 0;
                txFifoGetIndex = 0;
                txFifoPutIndex = 0;
                txEventFill = 0;
                txEventGetIndex = 0;
                txEventPutIndex = 0;
                for(var i = 0; i < 2; i++)
                {
                    rxFill[i] = 0;
                    rxGetIndex[i] = 0;
                    rxPutIndex[i] = 0;
                }
                ir &= ~(InterruptRxFIFO0Full
                    | InterruptRxFIFO0MessageLost
                    | InterruptRxFIFO1Full
                    | InterruptRxFIFO1MessageLost
                    | InterruptTxEventFIFOFull
                    | InterruptTxEventFIFOElementLost);
                ReloadTimeoutCounter();
                UpdateInterrupts();
            }

            private uint ReadErrorCounter()
            {
                var value = (uint)Math.Min(transmitErrors, 255)
                    | ((uint)Math.Min(receiveErrors, 127) << 8)
                    | (receiveErrors >= 128 ? 1U << 15 : 0U)
                    | ((uint)errorLogCounter << 16);
                errorLogCounter = 0;
                return value;
            }

            private uint ReadProtocolStatus()
            {
                var errorPassive = transmitErrors >= 128
                    || receiveErrors >= 128;
                var warning = transmitErrors >= 96 || receiveErrors >= 96;
                var busOff = transmitErrors > 255;
                uint activity;
                if((cccr & CccrInit) != 0) activity = 0;
                else if(txOperation.Busy) activity = 3;
                else activity = 1;
                var result = lastErrorCode
                    | (activity << 3)
                    | (errorPassive ? 1U << 5 : 0U)
                    | (warning ? 1U << 6 : 0U)
                    | (busOff ? 1U << 7 : 0U)
                    | (dataLastErrorCode << 8)
                    | (receivedEsi ? 1U << 11 : 0U)
                    | (receivedBrs ? 1U << 12 : 0U)
                    | (receivedFd ? 1U << 13 : 0U)
                    | (protocolException ? 1U << 14 : 0U);
                lastErrorCode = 7;
                dataLastErrorCode = 7;
                receivedEsi = false;
                receivedBrs = false;
                receivedFd = false;
                protocolException = false;
                return result;
            }

            private uint ReadTimestamp()
            {
                var mode = tscc & 3U;
                if(mode == 1U) return (uint)timestampCounter.Value & 0xFFFFU;
                if(mode == 2U) ExternalTimerModeRejectCount++;
                return 0;
            }

            private uint BuildRxFIFOStatus(int fifo)
            {
                var lost = fifo == 0
                    ? (ir & InterruptRxFIFO0MessageLost) != 0
                    : (ir & InterruptRxFIFO1MessageLost) != 0;
                return (uint)rxFill[fifo]
                    | ((uint)rxGetIndex[fifo] << 8)
                    | ((uint)rxPutIndex[fifo] << 16)
                    | (rxFill[fifo] == RxFIFOElements ? 1U << 24 : 0U)
                    | (lost ? 1U << 25 : 0U);
            }

            private uint BuildTxFIFOStatus()
            {
                var pending = CountBits(txbrp & TxBufferMask);
                var free = 3U - pending;
                var queue = (txbc & TxQueueMode) != 0;
                return (queue ? 0U : free)
                    | ((uint)txFifoGetIndex << 8)
                    | ((uint)txFifoPutIndex << 16)
                    | (pending == 3 ? 1U << 21 : 0U);
            }

            private uint BuildTxEventFIFOStatus()
            {
                return (uint)txEventFill
                    | ((uint)txEventGetIndex << 8)
                    | ((uint)txEventPutIndex << 16)
                    | (txEventFill == TxEventFIFOElements ? 1U << 24 : 0U)
                    | ((ir & InterruptTxEventFIFOElementLost) != 0
                        ? 1U << 25 : 0U);
            }

            private void AcknowledgeRxFIFO(int fifo, int index)
            {
                if(index >= RxFIFOElements || rxFill[fifo] == 0)
                {
                    InvalidFIFOAcknowledgeCount++;
                    return;
                }
                var consumed = ((index - rxGetIndex[fifo]
                    + RxFIFOElements) % RxFIFOElements) + 1;
                if(consumed > rxFill[fifo])
                {
                    InvalidFIFOAcknowledgeCount++;
                    return;
                }
                rxFill[fifo] -= consumed;
                rxGetIndex[fifo] = (index + 1) % RxFIFOElements;
            }

            private void AcknowledgeTxEventFIFO(int index)
            {
                if(index >= TxEventFIFOElements || txEventFill == 0)
                {
                    InvalidFIFOAcknowledgeCount++;
                    return;
                }
                var consumed = ((index - txEventGetIndex
                    + TxEventFIFOElements) % TxEventFIFOElements) + 1;
                if(consumed > txEventFill)
                {
                    InvalidFIFOAcknowledgeCount++;
                    return;
                }
                txEventFill -= consumed;
                txEventGetIndex = (index + 1) % TxEventFIFOElements;
            }

            private FilterResult FindFilter(CANMessageFrame message)
            {
                if(message.ExtendedFormat)
                {
                    var count = Math.Min((int)((rxgfc >> 24) & 0xFU),
                        ExtendedFilterElements);
                    for(var i = 0; i < count; i++)
                    {
                        var word0 = messageRam.ReadDoubleWordRaw(
                            ExtendedFilterOffset + i * 8);
                        var word1 = messageRam.ReadDoubleWordRaw(
                            ExtendedFilterOffset + i * 8 + 4);
                        var configuration = (int)((word0 >> 29) & 7U);
                        if(configuration == 0 || configuration == 7) continue;
                        var filter1 = word0 & ExtendedIdMask;
                        var filter2 = word1 & ExtendedIdMask;
                        var type = (int)((word1 >> 30) & 3U);
                        var id = message.Id & ExtendedIdMask;
                        bool matches;
                        switch(type)
                        {
                        case 0:
                            id &= xidam;
                            matches = filter1 <= id && id <= filter2;
                            break;
                        case 1:
                            matches = id == filter1 || id == filter2;
                            break;
                        case 2:
                            matches = (id & filter2) == (filter1 & filter2);
                            break;
                        default:
                            matches = filter1 <= id && id <= filter2;
                            break;
                        }
                        if(matches)
                            return new FilterResult(true, configuration, i);
                    }
                }
                else
                {
                    var count = Math.Min((int)((rxgfc >> 16) & 0x1FU),
                        StandardFilterElements);
                    for(var i = 0; i < count; i++)
                    {
                        var word = messageRam.ReadDoubleWordRaw(
                            StandardFilterOffset + i * 4);
                        var type = (int)((word >> 30) & 3U);
                        var configuration = (int)((word >> 27) & 7U);
                        if(configuration == 0 || configuration == 7
                            || type == 3) continue;
                        var filter1 = (word >> 16) & 0x7FFU;
                        var filter2 = word & 0x7FFU;
                        var id = message.Id & 0x7FFU;
                        bool matches;
                        switch(type)
                        {
                        case 0:
                            matches = filter1 <= id && id <= filter2;
                            break;
                        case 1:
                            matches = id == filter1 || id == filter2;
                            break;
                        default:
                            matches = (id & filter2) == (filter1 & filter2);
                            break;
                        }
                        if(matches)
                            return new FilterResult(true, configuration, i);
                    }
                }
                return new FilterResult(false, 0, 0);
            }

            private void StoreReceivedMessage(CANMessageFrame message,
                int fifo, int filterIndex, bool nonMatching,
                bool highPriority, bool extendedFilterList)
            {
                var overwrite = fifo == 0
                    ? (rxgfc & (1U << 9)) != 0
                    : (rxgfc & (1U << 8)) != 0;
                if(rxFill[fifo] == RxFIFOElements)
                {
                    if(!overwrite)
                    {
                        ir |= fifo == 0 ? InterruptRxFIFO0MessageLost
                            : InterruptRxFIFO1MessageLost;
                        RxFIFOBlockingDropCount++;
                        UpdateInterrupts();
                        return;
                    }
                    ir |= fifo == 0 ? InterruptRxFIFO0MessageLost
                        : InterruptRxFIFO1MessageLost;
                    rxGetIndex[fifo] = (rxGetIndex[fifo] + 1)
                        % RxFIFOElements;
                    RxFIFOOverwriteCount++;
                }

                var storedIndex = rxPutIndex[fifo];
                var offset = (fifo == 0 ? RxFIFO0Offset : RxFIFO1Offset)
                    + storedIndex * MessageElementSize;
                var word0 = message.ExtendedFormat
                    ? (message.Id & ExtendedIdMask) | (1U << 30)
                    : (message.Id & 0x7FFU) << 18;
                if(message.RemoteFrame) word0 |= 1U << 29;
                var dlc = EncodeDlc(message.Data.Length, message.FDFormat);
                var word1 = (uint)ReadTimestamp()
                    | ((uint)dlc << 16)
                    | (message.BitRateSwitch ? 1U << 20 : 0U)
                    | (message.FDFormat ? 1U << 21 : 0U)
                    | ((uint)(nonMatching ? 0x7F : filterIndex) << 24)
                    | (nonMatching ? 1U << 31 : 0U);
                messageRam.WriteDoubleWordRaw(offset, word0);
                messageRam.WriteDoubleWordRaw(offset + 4, word1);
                var storedBytes = Math.Min(message.Data.Length, 8);
                if(storedBytes != 0)
                {
                    var bytes = new byte[storedBytes];
                    Array.Copy(message.Data, bytes, storedBytes);
                    messageRam.WriteBytesRaw(offset + 8, bytes, storedBytes);
                }
                if(message.FDFormat && message.Data.Length > 8)
                    RxDiscardedFdByteCount +=
                        (ulong)(message.Data.Length - 8);

                rxPutIndex[fifo] = (rxPutIndex[fifo] + 1)
                    % RxFIFOElements;
                if(rxFill[fifo] < RxFIFOElements) rxFill[fifo]++;
                ir |= fifo == 0 ? InterruptRxFIFO0NewMessage
                    : InterruptRxFIFO1NewMessage;
                if(rxFill[fifo] == RxFIFOElements)
                    ir |= fifo == 0 ? InterruptRxFIFO0Full
                        : InterruptRxFIFO1Full;
                if(highPriority)
                {
                    SetHighPriorityStatus(filterIndex,
                        fifo == 0 ? 2 : 3, storedIndex,
                        extendedFilterList);
                }
                if(((tocc >> 1) & 3U) == (fifo == 0 ? 2U : 3U))
                    ReloadTimeoutCounter();
                UpdateInterrupts();
            }

            private void SetHighPriorityStatus(int filterIndex,
                int storageIndicator, int bufferIndex, bool extendedList)
            {
                hpms = (uint)(bufferIndex & 7)
                    | ((uint)(storageIndicator & 3) << 6)
                    | ((uint)(filterIndex & 0x1F) << 8)
                    | (extendedList ? 1U << 15 : 0U);
                ir |= InterruptHighPriorityMessage;
                UpdateInterrupts();
            }

            private void AddTransmissionRequests(uint requests)
            {
                requests &= ~txbrp;
                if(requests == 0) return;
                for(var i = 0; i < TxBufferElements; i++)
                {
                    var bit = 1U << i;
                    if((requests & bit) == 0) continue;
                    txbto &= ~bit;
                    txbcf &= ~bit;
                    txbrp |= bit;
                    txFifoPutIndex = (i + 1) % TxBufferElements;
                }
                StartNextTransmission();
            }

            private void CancelTransmissionRequests(uint requests)
            {
                for(var i = 0; i < TxBufferElements; i++)
                {
                    var bit = 1U << i;
                    if((requests & bit) == 0) continue;
                    if((txbrp & bit) == 0)
                    {
                        txbcf |= bit;
                        if((txbcie & bit) != 0)
                            ir |= InterruptTransmissionCancellationFinished;
                        CancelledTxCount++;
                    }
                    else if(activeTxBuffer == i)
                    {
                        // RM0456: a request after transmission start is
                        // resolved at end-of-frame; successful transmission
                        // sets both TXBTO and TXBCF.
                        txCancelPending |= bit;
                    }
                    else
                    {
                        txbrp &= ~bit;
                        txbcf |= bit;
                        if((txbcie & bit) != 0)
                            ir |= InterruptTransmissionCancellationFinished;
                        CancelledTxCount++;
                    }
                }
                if(txbrp == 0) ir |= InterruptTxFIFOEmpty;
                UpdateInterrupts();
                StartNextTransmission();
            }

            private void StartNextTransmission()
            {
                if(txOperation.Busy || txbrp == 0 || !ClockEnabled
                    || ResetAsserted || KernelFrequency == 0
                    || (cccr & (CccrInit | CccrCce | CccrMon)) != 0)
                    return;

                var selected = SelectNextTxBuffer();
                if(selected < 0) return;
                activeTxBuffer = selected;
                activeTxFrame = ReadTxFrame(selected);
                var timing = CalculateFrameTiming(activeTxFrame);
                LastFrameNominalBits = timing.NominalBits;
                LastFrameDataBits = timing.DataBits;
                LastDynamicStuffBits = timing.DynamicStuffBits;
                LastFixedStuffBits = timing.FixedStuffBits;
                scheduledTxCycles = timing.NominalBits
                    * GetNominalKernelCyclesPerBit()
                    + timing.DataBits * GetDataKernelCyclesPerBit();
                if(scheduledTxCycles == 0) scheduledTxCycles = 1;
                txOperation.Start(scheduledTxCycles);
            }

            private int SelectNextTxBuffer()
            {
                var pendingCount = CountBits(txbrp & TxBufferMask);
                if(pendingCount > 1) InternalArbitrationCount++;
                if((txbc & TxQueueMode) == 0)
                {
                    for(var delta = 0; delta < TxBufferElements; delta++)
                    {
                        var index = (txFifoGetIndex + delta)
                            % TxBufferElements;
                        if((txbrp & (1U << index)) != 0)
                        {
                            txFifoGetIndex = index;
                            return index;
                        }
                    }
                    return -1;
                }

                var selected = -1;
                TxFrame selectedFrame = null;
                for(var i = 0; i < TxBufferElements; i++)
                {
                    if((txbrp & (1U << i)) == 0) continue;
                    var candidate = ReadTxFrame(i);
                    if(selected < 0
                        || CompareArbitrationPriority(candidate,
                            selectedFrame) < 0)
                    {
                        selected = i;
                        selectedFrame = candidate;
                    }
                }
                return selected;
            }

            private TxFrame ReadTxFrame(int index)
            {
                var offset = TxBufferOffset + index * MessageElementSize;
                var word0 = messageRam.ReadDoubleWordRaw(offset);
                var word1 = messageRam.ReadDoubleWordRaw(offset + 4);
                var extended = (word0 & (1U << 30)) != 0;
                var remote = (word0 & (1U << 29)) != 0;
                var identifier = extended
                    ? word0 & ExtendedIdMask
                    : (word0 >> 18) & 0x7FFU;
                var fd = (word1 & (1U << 21)) != 0
                    && (cccr & CccrFdoe) != 0;
                var brs = fd && (word1 & (1U << 20)) != 0
                    && (cccr & CccrBrse) != 0;
                var dlc = (byte)((word1 >> 16) & 0xFU);
                var wireLength = DecodeDlc(dlc, fd);
                if(remote) wireLength = 0;
                var data = new byte[wireLength];
                var configured = Math.Min(wireLength, 8);
                if(configured != 0)
                {
                    var initial = messageRam.ReadBytesRaw(offset + 8,
                        configured);
                    Array.Copy(initial, data, configured);
                }
                if(fd && wireLength > 8)
                {
                    for(var i = 8; i < wireLength; i++) data[i] = 0xCC;
                    TxPaddedCcByteCount += (ulong)(wireLength - 8);
                }
                return new TxFrame(identifier, extended, remote, fd, brs,
                    dlc, data, (word1 & (1U << 23)) != 0,
                    (byte)(word1 >> 24));
            }

            private void CompleteTransmission()
            {
                var index = activeTxBuffer;
                var frame = activeTxFrame;
                if(index < 0 || frame == null) return;
                var bit = 1U << index;
                txbrp &= ~bit;
                txbto |= bit;
                CompletedTxCount++;
                lastErrorCode = 0;
                if(frame.Fd && frame.Brs) dataLastErrorCode = 0;
                if((txbtie & bit) != 0)
                    ir |= InterruptTransmissionCompleted;

                var cancellationFinished = (txCancelPending & bit) != 0;
                if(cancellationFinished)
                {
                    txCancelPending &= ~bit;
                    txbcf |= bit;
                    CancelledTxCount++;
                    if((txbcie & bit) != 0)
                        ir |= InterruptTransmissionCancellationFinished;
                }

                if(frame.EventFIFOControl)
                    StoreTxEvent(frame, cancellationFinished);

                var message = CANMessageFrame.CreateWithExtendedId(
                    frame.Extended ? frame.Identifier
                        : frame.Identifier << 18,
                    frame.Data, frame.Extended,
                    frame.Remote, frame.Fd, frame.Brs);
                if((cccr & CccrTest) != 0 && (test & TestLoopback) != 0)
                {
                    OnFrameReceived(message);
                }
                else
                {
                    var callback = FrameSent;
                    if(callback != null) callback(message);
                    // ICAN has no ACK/arbitration/sample feedback even with a
                    // CANHub subscriber, so successful completion is a
                    // documented digital-bus approximation.
                    CANHubWireFeedbackUnavailableCount++;
                }

                if((tocc & 1U) != 0 && ((tocc >> 1) & 3U) == 1U)
                    ReloadTimeoutCounter();
                if((txbc & TxQueueMode) == 0)
                    txFifoGetIndex = (index + 1) % TxBufferElements;
                if(txbrp == 0) ir |= InterruptTxFIFOEmpty;
                activeTxBuffer = -1;
                activeTxFrame = null;
                scheduledTxCycles = 0;
                UpdateInterrupts();
                StartNextTransmission();
            }

            private void StoreTxEvent(TxFrame frame, bool cancellation)
            {
                if(txEventFill == TxEventFIFOElements)
                {
                    ir |= InterruptTxEventFIFOElementLost;
                    UpdateInterrupts();
                    return;
                }
                var offset = TxEventFIFOOffset + txEventPutIndex * 8;
                var word0 = frame.Extended
                    ? frame.Identifier | (1U << 30)
                    : frame.Identifier << 18;
                if(frame.Remote) word0 |= 1U << 29;
                var word1 = (uint)ReadTimestamp()
                    | ((uint)frame.Dlc << 16)
                    | (frame.Brs ? 1U << 20 : 0U)
                    | (frame.Fd ? 1U << 21 : 0U)
                    | ((uint)(cancellation ? 2 : 1) << 22)
                    | ((uint)frame.Marker << 24);
                messageRam.WriteDoubleWordRaw(offset, word0);
                messageRam.WriteDoubleWordRaw(offset + 4, word1);
                txEventPutIndex = (txEventPutIndex + 1)
                    % TxEventFIFOElements;
                txEventFill++;
                ir |= InterruptTxEventFIFONewEntry;
                if(txEventFill == TxEventFIFOElements)
                    ir |= InterruptTxEventFIFOFull;
                UpdateInterrupts();
            }

            private static int CompareArbitrationPriority(TxFrame left,
                TxFrame right)
            {
                var leftBits = BuildArbitrationBits(left);
                var rightBits = BuildArbitrationBits(right);
                var count = Math.Min(leftBits.Count, rightBits.Count);
                for(var i = 0; i < count; i++)
                {
                    if(leftBits[i] == rightBits[i]) continue;
                    return leftBits[i] ? 1 : -1;
                }
                return leftBits.Count.CompareTo(rightBits.Count);
            }

            private static List<bool> BuildArbitrationBits(TxFrame frame)
            {
                var bits = new List<bool>();
                if(frame.Extended)
                {
                    AddBits(bits, frame.Identifier >> 18, 11);
                    bits.Add(true); // SRR
                    bits.Add(true); // IDE
                    AddBits(bits, frame.Identifier, 18);
                    bits.Add(frame.Remote);
                }
                else
                {
                    AddBits(bits, frame.Identifier, 11);
                    bits.Add(frame.Remote);
                    bits.Add(false); // IDE; standard wins equal-base ID
                }
                return bits;
            }

            private FrameTiming CalculateFrameTiming(TxFrame frame)
            {
                if(!frame.Fd) return CalculateClassicalTiming(frame);
                if((cccr & CccrNiso) != 0) NonIsoTimingApproximationCount++;
                var bits = new List<TimedBit>();
                AddTimedBit(bits, false, false); // SOF
                if(frame.Extended)
                {
                    AddTimedBits(bits, frame.Identifier >> 18, 11, false);
                    AddTimedBit(bits, true, false);  // SRR
                    AddTimedBit(bits, true, false);  // IDE
                    AddTimedBits(bits, frame.Identifier, 18, false);
                    AddTimedBit(bits, false, false); // RRS
                }
                else
                {
                    AddTimedBits(bits, frame.Identifier, 11, false);
                    AddTimedBit(bits, false, false); // RRS
                    AddTimedBit(bits, false, false); // IDE
                }
                AddTimedBit(bits, true, false);      // FDF
                AddTimedBit(bits, false, false);     // res
                AddTimedBit(bits, frame.Brs, false); // BRS itself nominal
                var dataPhase = frame.Brs;
                AddTimedBit(bits, false, dataPhase); // ESI
                AddTimedBits(bits, frame.Dlc, 4, dataPhase);
                foreach(var value in frame.Data)
                    AddTimedBits(bits, value, 8, dataPhase);

                ulong nominal;
                ulong data;
                ulong dynamicStuff;
                CountStuffed(bits, out nominal, out data,
                    out dynamicStuff);
                var crcLength = frame.Data.Length <= 16 ? 17UL : 21UL;
                var fixedStuff = frame.Data.Length <= 16 ? 6UL : 7UL;
                var crcField = 4UL + crcLength + fixedStuff;
                if(dataPhase) data += crcField;
                else nominal += crcField;
                // CRC delimiter, ACK slot/delimiter, EOF and intermission.
                nominal += 12UL;
                return new FrameTiming(nominal, data, dynamicStuff,
                    fixedStuff);
            }

            private static FrameTiming CalculateClassicalTiming(TxFrame frame)
            {
                var bits = new List<bool>();
                bits.Add(false); // SOF
                if(frame.Extended)
                {
                    AddBits(bits, frame.Identifier >> 18, 11);
                    bits.Add(true); // SRR
                    bits.Add(true); // IDE
                    AddBits(bits, frame.Identifier, 18);
                    bits.Add(frame.Remote);
                    bits.Add(false); // r1
                    bits.Add(false); // r0
                }
                else
                {
                    AddBits(bits, frame.Identifier, 11);
                    bits.Add(frame.Remote);
                    bits.Add(false); // IDE
                    bits.Add(false); // r0
                }
                AddBits(bits, frame.Dlc, 4);
                if(!frame.Remote)
                {
                    foreach(var value in frame.Data)
                        AddBits(bits, value, 8);
                }
                var crc = CalculateCrc15(bits);
                AddBits(bits, crc, 15);
                ulong stuffed;
                ulong ignoredData;
                ulong dynamicStuff;
                var timed = new List<TimedBit>(bits.Count);
                foreach(var bit in bits)
                    timed.Add(new TimedBit(bit, false));
                CountStuffed(timed, out stuffed, out ignoredData,
                    out dynamicStuff);
                return new FrameTiming(stuffed + 12UL, 0,
                    dynamicStuff, 0);
            }

            private static uint CalculateCrc15(List<bool> bits)
            {
                uint crc = 0;
                foreach(var bit in bits)
                {
                    var feedback = ((crc >> 14) & 1U)
                        ^ (bit ? 1U : 0U);
                    crc = (crc << 1) & 0x7FFFU;
                    if(feedback != 0) crc ^= 0x4599U;
                }
                return crc;
            }

            private static void CountStuffed(List<TimedBit> bits,
                out ulong nominal, out ulong data, out ulong stuff)
            {
                nominal = 0;
                data = 0;
                stuff = 0;
                if(bits.Count == 0) return;
                var last = bits[0].Value;
                var run = 0;
                foreach(var bit in bits)
                {
                    if(bit.Value == last) run++;
                    else
                    {
                        last = bit.Value;
                        run = 1;
                    }
                    if(bit.DataPhase) data++;
                    else nominal++;
                    if(run == 5)
                    {
                        if(bit.DataPhase) data++;
                        else nominal++;
                        stuff++;
                        last = !bit.Value;
                        run = 1;
                    }
                }
            }

            private static void AddBits(List<bool> bits, uint value,
                int count)
            {
                for(var bit = count - 1; bit >= 0; bit--)
                    bits.Add(((value >> bit) & 1U) != 0);
            }

            private static void AddTimedBits(List<TimedBit> bits,
                uint value, int count, bool dataPhase)
            {
                for(var bit = count - 1; bit >= 0; bit--)
                    bits.Add(new TimedBit(((value >> bit) & 1U) != 0,
                        dataPhase));
            }

            private static void AddTimedBit(List<TimedBit> bits,
                bool value, bool dataPhase) =>
                bits.Add(new TimedBit(value, dataPhase));

            private static int DecodeDlc(byte dlc, bool fd)
            {
                if(dlc <= 8) return dlc;
                if(!fd) return 8;
                switch(dlc)
                {
                case 9: return 12;
                case 10: return 16;
                case 11: return 20;
                case 12: return 24;
                case 13: return 32;
                case 14: return 48;
                default: return 64;
                }
            }

            private static byte EncodeDlc(int length, bool fd)
            {
                if(length <= 8) return (byte)length;
                if(!fd) return 8;
                switch(length)
                {
                case 12: return 9;
                case 16: return 10;
                case 20: return 11;
                case 24: return 12;
                case 32: return 13;
                case 48: return 14;
                default: return 15;
                }
            }

            private static bool IsValidFdLength(int length)
            {
                return length >= 0 && length <= 8
                    || length == 12 || length == 16 || length == 20
                    || length == 24 || length == 32 || length == 48
                    || length == 64;
            }

            private void RegisterProtocolError(bool dataPhase, uint code)
            {
                var oldWarning = receiveErrors >= 96 || transmitErrors >= 96;
                var oldPassive = receiveErrors >= 128
                    || transmitErrors >= 128;
                if((cccr & CccrAsm) == 0) receiveErrors++;
                if(errorLogCounter < 0xFF) errorLogCounter++;
                else ir |= InterruptErrorLoggingOverflow;
                ProtocolErrorCount++;
                if(dataPhase)
                {
                    dataLastErrorCode = code & 7U;
                    ir |= InterruptProtocolErrorData;
                }
                else
                {
                    lastErrorCode = code & 7U;
                    ir |= InterruptProtocolErrorArbitration;
                }
                var warning = receiveErrors >= 96 || transmitErrors >= 96;
                var passive = receiveErrors >= 128
                    || transmitErrors >= 128;
                if(warning != oldWarning) ir |= InterruptWarningStatus;
                if(passive != oldPassive) ir |= InterruptErrorPassive;
                UpdateInterrupts();
            }

            private void AccessReservedAddress()
            {
                UnsupportedRegisterAccessCount++;
                ir |= InterruptAccessReservedAddress;
                UpdateInterrupts();
            }

            private void UpdateInterrupts()
            {
                var active = ir & ie;
                var groups = new uint[]
                {
                    active & 0x000007U,
                    active & 0x000038U,
                    active & 0x0001C0U,
                    active & 0x001E00U,
                    active & 0x00E000U,
                    active & 0x030000U,
                    active & 0xFC0000U,
                };
                var line0 = false;
                var line1 = false;
                for(var group = 0; group < groups.Length; group++)
                {
                    if(groups[group] == 0) continue;
                    if((ils & (1U << group)) != 0) line1 = true;
                    else line0 = true;
                }
                Int0.Set((ile & 1U) != 0 && line0);
                Int1.Set((ile & 2U) != 0 && line1);
            }

            private void UpdateTimerConfiguration()
            {
                var nominalCycles = GetNominalKernelCyclesPerBit();
                var tcp = ((tscc >> 16) & 0xFU) + 1U;
                var divisor = nominalCycles * tcp;
                if(KernelFrequency != 0 && divisor != 0)
                {
                    var frequency = KernelFrequency / divisor;
                    if(frequency == 0) frequency = 1;
                    timestampCounter.Frequency = frequency;
                    timeoutCounter.Frequency = frequency;
                }
                var runnable = ClockEnabled && !ResetAsserted
                    && KernelFrequency != 0 && (cccr & CccrInit) == 0;
                timestampCounter.Enabled = runnable && (tscc & 3U) == 1U;
                if((tscc & 3U) == 2U)
                    ExternalTimerModeRejectCount++;
                if(!runnable) timeoutCounter.Enabled = false;
                else if((tocc & 1U) != 0
                    && ((tocc >> 1) & 3U) == 0U)
                    timeoutCounter.Enabled = true;
            }

            private void ReloadTimeoutCounter()
            {
                var top = (tocc >> 16) & 0xFFFFU;
                timeoutCounter.Limit = top == 0 ? 1U : top;
                timeoutCounter.ResetValue();
                timeoutCounter.Enabled = ClockEnabled && !ResetAsserted
                    && KernelFrequency != 0 && (cccr & CccrInit) == 0
                    && (tocc & 1U) != 0;
            }

            private ulong GetInputDivider()
            {
                var value = ckdiv & 0xFU;
                return value == 0 ? 1UL : (ulong)value * 2UL;
            }

            private void CountReservedBits(uint value, uint mask)
            {
                ReservedBitWriteCount += CountBits(value & ~mask);
            }

            private static uint CountBits(uint value)
            {
                uint result = 0;
                while(value != 0)
                {
                    value &= value - 1;
                    result++;
                }
                return result;
            }

            public readonly GPIO Int0;
            public readonly GPIO Int1;
            public readonly GPIO SecurityIllegalAccess;
            public bool ClockEnabled { get; private set; }
            public bool ResetAsserted { get; private set; }
            public bool SecureOnly { get; private set; }
            public bool PrivilegedOnly { get; private set; }
            public ulong KernelFrequency { get; private set; }
            public ulong ApbFrequency { get; private set; }
            public int ReceiveErrors => receiveErrors;
            public int TransmitErrors => transmitErrors;

            public ulong LastFrameNominalBits;
            public ulong LastFrameDataBits;
            public ulong LastDynamicStuffBits;
            public ulong LastFixedStuffBits;
            public ulong CompletedTxCount;
            public ulong ReceivedFrameCount;
            public ulong RejectedFrameCount;
            public ulong FilterMatchCount;
            public ulong RxFIFOOverwriteCount;
            public ulong RxFIFOBlockingDropCount;
            public ulong TxPaddedCcByteCount;
            public ulong RxDiscardedFdByteCount;
            public ulong CancelledTxCount;
            public ulong InternalArbitrationCount;
            public ulong CANHubWireFeedbackUnavailableCount;
            public ulong ClockGatedAccessCount;
            public ulong SecurityViolationCount;
            public ulong PrivilegeViolationCount;
            public ulong ConfigurationProtectedWriteCount;
            public ulong ReservedBitWriteCount;
            public ulong UnsupportedRegisterAccessCount;
            public ulong ReadOnlyWriteCount;
            public ulong MessageRAMWatchdogApproximationCount;
            public ulong NonIsoTimingApproximationCount;
            public ulong ExternalTimerModeRejectCount;
            public ulong InvalidFdFrameCount;
            public ulong ProtocolErrorCount;
            public ulong ComponentIdentificationGapCount;
            public ulong UnsupportedSignalCount;
            public ulong InactiveBusFrameCount;
            public ulong InvalidFIFOAcknowledgeCount;
            public ulong ElectricalLayerRejectCount;
            public ulong OscillatorToleranceRejectCount;
            public ulong MultiNodeBitArbitrationRejectCount;
            public ulong BoschPrivateRtlRejectCount;

            private sealed class FilterResult
            {
                public FilterResult(bool matched, int configuration,
                    int index)
                {
                    Matched = matched;
                    Configuration = configuration;
                    Index = index;
                }
                public readonly bool Matched;
                public readonly int Configuration;
                public readonly int Index;
            }

            private sealed class TxFrame
            {
                public TxFrame(uint identifier, bool extended, bool remote,
                    bool fd, bool brs, byte dlc, byte[] data,
                    bool eventFIFOControl, byte marker)
                {
                    Identifier = identifier;
                    Extended = extended;
                    Remote = remote;
                    Fd = fd;
                    Brs = brs;
                    Dlc = dlc;
                    Data = data;
                    EventFIFOControl = eventFIFOControl;
                    Marker = marker;
                }
                public readonly uint Identifier;
                public readonly bool Extended;
                public readonly bool Remote;
                public readonly bool Fd;
                public readonly bool Brs;
                public readonly byte Dlc;
                public readonly byte[] Data;
                public readonly bool EventFIFOControl;
                public readonly byte Marker;
            }

            private struct TimedBit
            {
                public TimedBit(bool value, bool dataPhase)
                {
                    Value = value;
                    DataPhase = dataPhase;
                }
                public readonly bool Value;
                public readonly bool DataPhase;
            }

            private struct FrameTiming
            {
                public FrameTiming(ulong nominalBits, ulong dataBits,
                    ulong dynamicStuffBits, ulong fixedStuffBits)
                {
                    NominalBits = nominalBits;
                    DataBits = dataBits;
                    DynamicStuffBits = dynamicStuffBits;
                    FixedStuffBits = fixedStuffBits;
                }
                public readonly ulong NominalBits;
                public readonly ulong DataBits;
                public readonly ulong DynamicStuffBits;
                public readonly ulong FixedStuffBits;
            }

            private sealed class KernelOperation
            {
                public KernelOperation(PhysicalState parent, IMachine machine,
                    IPeripheral owner, string name, Action completion)
                {
                    this.parent = parent;
                    this.completion = completion;
                    timer = new LimitTimer(machine.ClockSource,
                        frequency: parent.KernelFrequency, owner: owner,
                        localName: name, limit: UInt64.MaxValue,
                        direction: Direction.Ascending, enabled: false,
                        workMode: WorkMode.OneShot, eventEnabled: true,
                        autoUpdate: false);
                    timer.LimitReached += Complete;
                }

                public bool Busy => busy;
                public ulong Remaining => !busy || timer.Value >= timer.Limit
                    ? 0UL : timer.Limit - timer.Value;

                public void Start(ulong cycles)
                {
                    busy = true;
                    timer.Limit = cycles;
                    timer.ResetValue();
                    UpdateRunnable();
                }

                public void Cancel()
                {
                    busy = false;
                    timer.Enabled = false;
                    timer.ClearInterrupt();
                    timer.ResetValue();
                }

                public void UpdateFrequency(ulong frequency)
                {
                    if(frequency != 0) timer.Frequency = frequency;
                }

                public void UpdateRunnable()
                {
                    timer.Enabled = busy && parent.ClockEnabled
                        && !parent.ResetAsserted
                        && parent.KernelFrequency != 0;
                }

                private void Complete()
                {
                    lock(parent.sync)
                    {
                        timer.Enabled = false;
                        timer.ClearInterrupt();
                        if(!busy) return;
                        busy = false;
                        completion();
                    }
                }

                private readonly PhysicalState parent;
                private readonly LimitTimer timer;
                private readonly Action completion;
                private bool busy;
            }

            private readonly object sync = new object();
            private readonly IMachine machine;
            private readonly IPeripheral owner;
            private readonly STM32U5_FDCANMessageRAM messageRam;
            private readonly KernelOperation txOperation;
            private readonly LimitTimer timestampCounter;
            private readonly LimitTimer timeoutCounter;
            private readonly int[] rxFill = new int[2];
            private readonly int[] rxGetIndex = new int[2];
            private readonly int[] rxPutIndex = new int[2];

            private uint dbtp;
            private uint test;
            private uint rwd;
            private uint cccr;
            private uint nbtp;
            private uint tscc;
            private uint tocc;
            private uint tdcr;
            private uint ir;
            private uint ie;
            private uint ils;
            private uint ile;
            private uint rxgfc;
            private uint xidam;
            private uint hpms;
            private uint txbc;
            private uint txbrp;
            private uint txbto;
            private uint txbcf;
            private uint txbtie;
            private uint txbcie;
            private uint ckdiv;
            private uint txCancelPending;
            private int txFifoGetIndex;
            private int txFifoPutIndex;
            private int txEventFill;
            private int txEventGetIndex;
            private int txEventPutIndex;
            private int activeTxBuffer;
            private TxFrame activeTxFrame;
            private ulong scheduledTxCycles;
            private uint lastErrorCode;
            private uint dataLastErrorCode;
            private int receiveErrors;
            private int transmitErrors;
            private int errorLogCounter;
            private bool protocolException;
            private bool receivedFd;
            private bool receivedBrs;
            private bool receivedEsi;

            private const uint CoreReleaseReset = 0x32141218U;
            private const uint EndianReset = 0x87654321U;
            private const uint DataBitTimingReset = 0x00000A33U;
            private const uint NominalBitTimingReset = 0x06000A03U;
            private const uint TimeoutConfigReset = 0xFFFF0000U;
            private const uint DataBitTimingMask = 0x009F1FFFU;
            private const uint TestMask = 0x000000F0U;
            private const uint TestWritableMask = 0x00000070U;
            private const uint TestLoopback = 1U << 4;
            private const uint RamWatchdogConfigMask = 0x000000FFU;
            private const uint CccrInit = 1U << 0;
            private const uint CccrCce = 1U << 1;
            private const uint CccrAsm = 1U << 2;
            private const uint CccrCsa = 1U << 3;
            private const uint CccrCsr = 1U << 4;
            private const uint CccrMon = 1U << 5;
            private const uint CccrTest = 1U << 7;
            private const uint CccrFdoe = 1U << 8;
            private const uint CccrBrse = 1U << 9;
            private const uint CccrNiso = 1U << 15;
            private const uint CccrMask = 0x0000F3FFU;
            private const uint CccrProtectedMask = 0x0000F3E4U;
            private const uint NominalBitTimingMask = 0xFEFFFFFFU;
            private const uint TimestampConfigMask = 0x000F0003U;
            private const uint TimeoutConfigMask = 0xFFFF0007U;
            private const uint TransmitterDelayMask = 0x00007F7FU;
            private const uint InterruptMask = 0x00FFFFFFU;
            private const uint InterruptLineSelectMask = 0x0000007FU;
            private const uint InterruptLineEnableMask = 0x00000003U;
            private const uint GlobalFilterMask = 0x0F1F033FU;
            private const uint ExtendedIdMask = 0x1FFFFFFFU;
            private const uint TxBufferConfigurationMask = 1U << 24;
            private const uint TxQueueMode = 1U << 24;
            private const uint TxBufferMask = 0x7U;
            private const uint ClockDividerMask = 0xFU;

            private const uint InterruptRxFIFO0NewMessage = 1U << 0;
            private const uint InterruptRxFIFO0Full = 1U << 1;
            private const uint InterruptRxFIFO0MessageLost = 1U << 2;
            private const uint InterruptRxFIFO1NewMessage = 1U << 3;
            private const uint InterruptRxFIFO1Full = 1U << 4;
            private const uint InterruptRxFIFO1MessageLost = 1U << 5;
            private const uint InterruptHighPriorityMessage = 1U << 6;
            private const uint InterruptTransmissionCompleted = 1U << 7;
            private const uint InterruptTransmissionCancellationFinished =
                1U << 8;
            private const uint InterruptTxFIFOEmpty = 1U << 9;
            private const uint InterruptTxEventFIFONewEntry = 1U << 10;
            private const uint InterruptTxEventFIFOFull = 1U << 11;
            private const uint InterruptTxEventFIFOElementLost = 1U << 12;
            private const uint InterruptTimestampWraparound = 1U << 13;
            private const uint InterruptTimeoutOccurred = 1U << 15;
            private const uint InterruptErrorLoggingOverflow = 1U << 16;
            private const uint InterruptErrorPassive = 1U << 17;
            private const uint InterruptWarningStatus = 1U << 18;
            private const uint InterruptProtocolErrorArbitration = 1U << 21;
            private const uint InterruptProtocolErrorData = 1U << 22;
            private const uint InterruptAccessReservedAddress = 1U << 23;

            private const int StandardFilterOffset = 0x000;
            private const int ExtendedFilterOffset = 0x070;
            private const int RxFIFO0Offset = 0x0B0;
            private const int RxFIFO1Offset = 0x188;
            private const int TxEventFIFOOffset = 0x260;
            private const int TxBufferOffset = 0x278;
            private const int StandardFilterElements = 28;
            private const int ExtendedFilterElements = 8;
            private const int RxFIFOElements = 3;
            private const int TxEventFIFOElements = 3;
            private const int TxBufferElements = 3;
            private const int MessageElementSize = 72;
        }

        private readonly PhysicalState state;
        private readonly bool secureAlias;
        private readonly bool privilegedAccess;
        private const long RegisterWindowSize = 0x400;
        private const int ClockEnableInputValue = 0;
        private const int ResetInputValue = 1;
        private const int SecureAttributionInputValue = 2;
        private const int PrivilegedAttributionInputValue = 3;
    }
}
