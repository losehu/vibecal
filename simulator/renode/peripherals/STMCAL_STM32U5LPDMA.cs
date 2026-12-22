// STM32U575 LPDMA1 direct-transfer model.
//
// The register layout and direct-transfer rules below follow RM0456 rev. 7,
// chapter 18, and the exact STM32U575 CMSIS device header.  This model is a
// real Renode bus master: every accepted source read and destination write is
// issued through SystemBus.  It deliberately does not turn unsupported
// linked-list, trigger, autonomous low-power, or concurrent-arbitration cases
// into successful copies; those paths are rejected and separately counted.
//
// Timing boundary: RM0456 specifies that one LPDMA direct single is an atomic
// AHB read followed immediately by an AHB write.  The model therefore uses a
// two-HCLK minimum virtual-time boundary per single.  Target wait states,
// bridges, and the weighted arbiter's implementation latency are not public,
// so cycle timing beyond that public lower bound is explicitly partial.

using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public class STM32U5_LPDMA1 : IDoubleWordPeripheral, IKnownSize,
        IGPIOReceiver, ISTM32U5HClockConsumer
    {
        public STM32U5_LPDMA1(IMachine machine, bool secureAlias = true,
            bool privilegedAccess = true, ulong hclkFrequency = 160000000,
            bool clockEnabled = false, bool trustZoneEnabled = true,
            STM32U5_LPDMA1 sharedDma = null,
            ISTM32U5HClockProvider clockProvider = null)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            this.secureAlias = secureAlias;
            this.privilegedAccess = privilegedAccess;

            if(sharedDma != null)
            {
                if(clockProvider != null)
                {
                    throw new ConstructionException(
                        "Only the physical STM32U5 LPDMA frontend may "
                        + "register an HCLK provider");
                }
                state = sharedDma.state;
            }
            else
            {
                var initialHclkFrequency = clockProvider == null
                    ? hclkFrequency
                    : clockProvider.GetHClockFrequency();
                state = new PhysicalState(machine, this, initialHclkFrequency,
                    clockEnabled, trustZoneEnabled);
                if(clockProvider != null)
                {
                    clockProvider.RegisterHClockConsumer(this);
                }
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            return state.Read(offset, secureAlias, privilegedAccess);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            state.Write(offset, value, secureAlias, privilegedAccess);
        }

        public void Reset()
        {
            state.Reset();
        }

        public void OnGPIO(int number, bool value)
        {
            if(number >= 0 && number < RequestCountValue)
            {
                state.SetRequest(number, value);
                return;
            }

            switch(number)
            {
            case ClockEnableInputValue:
                state.SetClockEnabled(value);
                break;
            case ResetInputValue:
                state.SetReset(value);
                break;
            default:
                state.RecordUnsupportedSignal(number);
                break;
            }
        }

        public bool GetRequestLevel(int request)
        {
            return state.GetRequestLevel(request);
        }

        // There is no low-power/RCC state in this standalone model.  A caller
        // must not infer autonomous Stop-mode execution from ordinary direct
        // transfers.  This method is an explicit, testable rejection point.
        public bool SetAutonomousMode(bool enabled)
        {
            return state.SetAutonomousMode(enabled);
        }

        public void SetClockEnabled(bool enabled)
        {
            state.SetClockEnabled(enabled);
        }

        public void SetReset(bool asserted)
        {
            state.SetReset(asserted);
        }

        public void UpdateHclkFrequency(ulong frequency)
        {
            state.UpdateHclkFrequency(frequency);
        }

        public void UpdateHClockFrequency(ulong frequency)
        {
            state.UpdateHclkFrequency(frequency);
        }

        void ISTM32U5HClockConsumer.UpdateHClockFrequency(ulong frequency)
        {
            state.UpdateHclkFrequency(frequency);
        }

        public GPIO IRQ0 => state.IRQs[0];
        public GPIO IRQ1 => state.IRQs[1];
        public GPIO IRQ2 => state.IRQs[2];
        public GPIO IRQ3 => state.IRQs[3];
        public GPIO Channel0TransferComplete => state.TransferCompletes[0];
        public GPIO Channel1TransferComplete => state.TransferCompletes[1];
        public GPIO Channel2TransferComplete => state.TransferCompletes[2];
        public GPIO Channel3TransferComplete => state.TransferCompletes[3];
        public GPIO SecurityIllegalAccess => state.SecurityIllegalAccess;
        public GPIO PrivilegeIllegalAccess => state.PrivilegeIllegalAccess;
        public GPIO ClockRequest => state.ClockRequest;

        public bool SecureAlias => secureAlias;
        public bool PrivilegedAccess => privilegedAccess;
        public bool TrustZoneEnabled => state.TrustZoneEnabled;
        public bool ClockEnabled => state.ClockEnabled;
        public bool ResetAsserted => state.ResetAsserted;
        public ulong HclkFrequency => state.HclkFrequency;
        public int ChannelCount => ChannelCountValue;
        public int RequestCount => RequestCountValue;
        public int HighestMappedRequest => HighestMappedRequestValue;
        public int Lptim1UpdateRequest => Lptim1UpdateRequestValue;
        public int Lptim3UpdateRequest => Lptim3UpdateRequestValue;
        public int Channel0IrqNumber => 114;
        public int Channel1IrqNumber => 115;
        public int Channel2IrqNumber => 116;
        public int Channel3IrqNumber => 117;
        public int ClockEnableInput => ClockEnableInputValue;
        public int ResetInput => ResetInputValue;
        public long RccResetOffset => 0x6C;
        public uint RccResetMask => 1U << 9;
        public long RccEnableOffset => 0x94;
        public uint RccEnableMask => 1U << 9;
        public long RccSleepEnableOffset => 0xBC;
        public uint RccSleepEnableMask => 1U << 9;
        public long RccAutonomousEnableOffset => 0xD8;
        public uint RccAutonomousEnableMask => 1U << 28;
        public ulong ExpectedNonSecureBase => NonSecureBase;
        public ulong ExpectedSecureBase => SecureBase;
        public ulong NonSecureSram4Base => Sram4NonSecureBase;
        public ulong SecureSram4Base => Sram4SecureBase;
        public uint Sram4Size => Sram4SizeValue;
        public uint ChannelRegisterStride => ChannelStride;
        public uint Transfer1RegisterMask => Transfer1Mask;
        public uint Transfer2RegisterMask => Transfer2Mask;
        public uint ControlRegisterMask => ControlStoredMask;
        public uint EventFlagMask => EventFlags;
        public bool TimingIsPartial => true;
        public string TimingBoundary =>
            "RM0456 direct singles use a virtual two-HCLK minimum (one AHB "
            + "read immediately followed by one AHB write); target wait "
            + "states, bridge latency and concurrent weighted arbitration "
            + "are not publicly fixed and remain behavioral-partial";
        public string UnsupportedBoundary =>
            "linked-list execution, active TRIGPOL modes, Stop-mode "
            + "autonomy and concurrent-channel arbitration are rejected "
            + "with counters; they never report a successful copy";

        public ulong RejectedLinkedListCount =>
            state.RejectedLinkedListCount;
        public ulong RejectedTriggerCount => state.RejectedTriggerCount;
        public ulong RejectedAutonomousCount =>
            state.RejectedAutonomousCount;
        public ulong RejectedArbitrationCount =>
            state.RejectedArbitrationCount;
        public ulong UnsupportedRequestCount => state.UnsupportedRequestCount;
        public ulong UnsupportedRequestProtocolCount =>
            state.UnsupportedRequestProtocolCount;
        public ulong UnsupportedSignalCount => state.UnsupportedSignalCount;
        public ulong UnsupportedRegisterAccessCount =>
            state.UnsupportedRegisterAccessCount;
        public ulong SecurityViolationCount => state.SecurityViolationCount;
        public ulong PrivilegeViolationCount => state.PrivilegeViolationCount;
        public ulong InvalidAddressCount => state.InvalidAddressCount;
        public ulong BusErrorCount => state.BusErrorCount;
        public ulong InvalidProgrammingSequenceCount =>
            state.InvalidProgrammingSequenceCount;
        public ulong TimingApproximationCount =>
            state.TimingApproximationCount;
        public ulong PrivilegeAttributeApproximationCount =>
            state.PrivilegeAttributeApproximationCount;
        public ulong CompletedSingleCount => state.CompletedSingleCount;
        public ulong CompletedBlockCount => state.CompletedBlockCount;
        public ulong CompletedSuspensionCount =>
            state.CompletedSuspensionCount;
        public ulong AbortCount => state.AbortCount;
        public ulong BehavioralGapEventCount =>
            state.BehavioralGapEventCount;
        public long Size => RegisterWindowSize;

        private readonly PhysicalState state;
        private readonly bool secureAlias;
        private readonly bool privilegedAccess;

        private const int ChannelCountValue = 4;
        private const int RequestCountValue = 32;
        private const int HighestMappedRequestValue = 16;
        private const int Lptim1UpdateRequestValue = 13;
        private const int Lptim3UpdateRequestValue = 16;
        private const int ClockEnableInputValue = 32;
        private const int ResetInputValue = 33;
        private const long RegisterWindowSize = 0x1000;
        private const ulong NonSecureBase = 0x46025000UL;
        private const ulong SecureBase = 0x56025000UL;
        private const ulong Sram4NonSecureBase = 0x28000000UL;
        private const ulong Sram4SecureBase = 0x38000000UL;
        private const uint Sram4SizeValue = 0x4000U;

        private const uint ChannelStride = 0x80U;
        private const uint Transfer1Mask = 0x800B880BU;
        private const uint Transfer2Mask = 0xC31FCA1FU;
        private const uint ControlStoredMask = 0x00C17F05U;
        private const uint EventFlags = 0x00007F00U;

        private sealed class PhysicalState
        {
            public PhysicalState(IMachine machine, STM32U5_LPDMA1 owner,
                ulong hclkFrequency, bool clockEnabled,
                bool trustZoneEnabled)
            {
                this.owner = owner;
                bus = machine.GetSystemBus(owner);
                this.hclkFrequency = hclkFrequency;
                this.clockEnabled = clockEnabled;
                TrustZoneEnabled = trustZoneEnabled;

                SecurityIllegalAccess = new GPIO();
                PrivilegeIllegalAccess = new GPIO();
                ClockRequest = new GPIO();
                for(var index = 0; index < ChannelCountValue; index++)
                {
                    channels[index] = new Channel();
                    IRQs[index] = new GPIO();
                    TransferCompletes[index] = new GPIO();
                    var capturedIndex = index;
                    operations[index] = new HclkOperation(this, machine,
                        owner, "lpdma1Channel" + index,
                        () => OnSingleBoundary(capturedIndex));
                }
                Reset();
            }

            public uint Read(long offset, bool secure, bool privileged)
            {
                lock(locker)
                {
                    if(!IsValidOffset(offset))
                    {
                        UnsupportedRegisterAccessCount++;
                        return 0;
                    }

                    switch((GlobalRegisters)offset)
                    {
                    case GlobalRegisters.SecureConfiguration:
                        return secureConfiguration;
                    case GlobalRegisters.PrivilegedConfiguration:
                        return privilegedConfiguration;
                    case GlobalRegisters.ConfigurationLock:
                        return configurationLock;
                    case GlobalRegisters.NonSecureMaskedInterruptStatus:
                        return GetMaskedInterruptStatus(false, privileged);
                    case GlobalRegisters.SecureMaskedInterruptStatus:
                        if(!secure)
                        {
                            RecordSecurityViolation();
                            return 0;
                        }
                        return GetMaskedInterruptStatus(true, privileged);
                    default:
                        break;
                    }

                    if(!TryDecodeChannelOffset(offset, out var index,
                        out var channelOffset))
                    {
                        UnsupportedRegisterAccessCount++;
                        return 0;
                    }
                    if(!CanAccessChannel(index, secure, privileged))
                    {
                        return 0;
                    }
                    return ReadChannel(index, channelOffset, secure);
                }
            }

            public void Write(long offset, uint value, bool secure,
                bool privileged)
            {
                lock(locker)
                {
                    if(resetAsserted)
                    {
                        return;
                    }
                    if(!IsValidOffset(offset))
                    {
                        UnsupportedRegisterAccessCount++;
                        return;
                    }

                    switch((GlobalRegisters)offset)
                    {
                    case GlobalRegisters.SecureConfiguration:
                        WriteSecureConfiguration(value, secure, privileged);
                        return;
                    case GlobalRegisters.PrivilegedConfiguration:
                        WritePrivilegedConfiguration(value, secure,
                            privileged);
                        return;
                    case GlobalRegisters.ConfigurationLock:
                        WriteConfigurationLock(value, secure, privileged);
                        return;
                    case GlobalRegisters.NonSecureMaskedInterruptStatus:
                    case GlobalRegisters.SecureMaskedInterruptStatus:
                        UnsupportedRegisterAccessCount++;
                        return;
                    default:
                        break;
                    }

                    if(!TryDecodeChannelOffset(offset, out var index,
                        out var channelOffset))
                    {
                        UnsupportedRegisterAccessCount++;
                        return;
                    }
                    if(!CanAccessChannel(index, secure, privileged))
                    {
                        return;
                    }
                    WriteChannel(index, channelOffset, value, secure,
                        privileged);
                }
            }

            public void Reset()
            {
                lock(locker)
                {
                    secureConfiguration = 0;
                    privilegedConfiguration = 0;
                    configurationLock = 0;
                    activeExecutingChannel = -1;
                    Array.Clear(requestLevels, 0, requestLevels.Length);
                    for(var index = 0; index < ChannelCountValue; index++)
                    {
                        operations[index].Cancel();
                        ResetFullChannel(channels[index]);
                    }

                    RejectedLinkedListCount = 0;
                    RejectedTriggerCount = 0;
                    RejectedAutonomousCount = 0;
                    RejectedArbitrationCount = 0;
                    UnsupportedRequestCount = 0;
                    UnsupportedRequestProtocolCount = 0;
                    UnsupportedSignalCount = 0;
                    UnsupportedRegisterAccessCount = 0;
                    SecurityViolationCount = 0;
                    PrivilegeViolationCount = 0;
                    InvalidAddressCount = 0;
                    BusErrorCount = 0;
                    InvalidProgrammingSequenceCount = 0;
                    TimingApproximationCount = 0;
                    PrivilegeAttributeApproximationCount = 0;
                    CompletedSingleCount = 0;
                    CompletedBlockCount = 0;
                    CompletedSuspensionCount = 0;
                    AbortCount = 0;
                    UpdateOutputs();
                }
            }

            public void SetRequest(int request, bool value)
            {
                if(request < 0 || request >= RequestCountValue)
                {
                    throw new ArgumentOutOfRangeException(nameof(request));
                }
                lock(locker)
                {
                    var rising = value && !requestLevels[request];
                    requestLevels[request] = value;
                    if(rising && !resetAsserted)
                    {
                        ServiceRequest(request);
                    }
                    UpdateOutputs();
                }
            }

            public bool GetRequestLevel(int request)
            {
                if(request < 0 || request >= RequestCountValue)
                {
                    throw new ArgumentOutOfRangeException(nameof(request));
                }
                lock(locker)
                {
                    return requestLevels[request];
                }
            }

            public bool SetAutonomousMode(bool enabled)
            {
                lock(locker)
                {
                    if(enabled)
                    {
                        RejectedAutonomousCount++;
                        owner.Log(LogLevel.Warning,
                            "LPDMA1 Stop-mode autonomy requires RCC/PWR "
                            + "domain state and was rejected");
                    }
                    return false;
                }
            }

            public void SetClockEnabled(bool enabled)
            {
                lock(locker)
                {
                    clockEnabled = enabled;
                    for(var index = 0; index < ChannelCountValue; index++)
                    {
                        operations[index].SetClockEnabled(enabled
                            && !resetAsserted && hclkFrequency != 0);
                    }
                    UpdateOutputs();
                }
            }

            public void SetReset(bool asserted)
            {
                lock(locker)
                {
                    if(asserted && !resetAsserted)
                    {
                        resetAsserted = true;
                        Reset();
                        resetAsserted = true;
                    }
                    else if(!asserted)
                    {
                        resetAsserted = false;
                    }
                    for(var index = 0; index < ChannelCountValue; index++)
                    {
                        operations[index].SetClockEnabled(clockEnabled
                            && !resetAsserted && hclkFrequency != 0);
                    }
                    UpdateOutputs();
                }
            }

            public void UpdateHclkFrequency(ulong frequency)
            {
                lock(locker)
                {
                    hclkFrequency = frequency;
                    for(var index = 0; index < ChannelCountValue; index++)
                    {
                        operations[index].UpdateFrequency(frequency);
                        operations[index].SetClockEnabled(clockEnabled
                            && !resetAsserted && frequency != 0);
                    }
                }
            }

            public void RecordUnsupportedSignal(int number)
            {
                lock(locker)
                {
                    UnsupportedSignalCount++;
                    owner.Log(LogLevel.Warning,
                        "Ignoring unsupported LPDMA1 GPIO input {0}; "
                        + "requests are 0..31, clock is 32, reset is 33",
                        number);
                }
            }

            public readonly GPIO[] IRQs = new GPIO[ChannelCountValue];
            public readonly GPIO[] TransferCompletes =
                new GPIO[ChannelCountValue];
            public readonly GPIO SecurityIllegalAccess;
            public readonly GPIO PrivilegeIllegalAccess;
            public readonly GPIO ClockRequest;
            public readonly bool TrustZoneEnabled;

            public bool ClockEnabled
            {
                get
                {
                    lock(locker)
                    {
                        return clockEnabled;
                    }
                }
            }

            public bool ResetAsserted
            {
                get
                {
                    lock(locker)
                    {
                        return resetAsserted;
                    }
                }
            }

            public ulong HclkFrequency
            {
                get
                {
                    lock(locker)
                    {
                        return hclkFrequency;
                    }
                }
            }

            public ulong RejectedLinkedListCount { get; private set; }
            public ulong RejectedTriggerCount { get; private set; }
            public ulong RejectedAutonomousCount { get; private set; }
            public ulong RejectedArbitrationCount { get; private set; }
            public ulong UnsupportedRequestCount { get; private set; }
            public ulong UnsupportedRequestProtocolCount { get; private set; }
            public ulong UnsupportedSignalCount { get; private set; }
            public ulong UnsupportedRegisterAccessCount { get; private set; }
            public ulong SecurityViolationCount { get; private set; }
            public ulong PrivilegeViolationCount { get; private set; }
            public ulong InvalidAddressCount { get; private set; }
            public ulong BusErrorCount { get; private set; }
            public ulong InvalidProgrammingSequenceCount { get; private set; }
            public ulong TimingApproximationCount { get; private set; }
            public ulong PrivilegeAttributeApproximationCount
            {
                get;
                private set;
            }
            public ulong CompletedSingleCount { get; private set; }
            public ulong CompletedBlockCount { get; private set; }
            public ulong CompletedSuspensionCount { get; private set; }
            public ulong AbortCount { get; private set; }
            public ulong BehavioralGapEventCount =>
                RejectedLinkedListCount + RejectedTriggerCount
                + RejectedAutonomousCount + RejectedArbitrationCount
                + UnsupportedRequestCount
                + UnsupportedRequestProtocolCount;

            private uint ReadChannel(int index, long offset, bool secure)
            {
                var channel = channels[index];
                switch((ChannelRegisters)offset)
                {
                case ChannelRegisters.LinkedListBaseAddress:
                    return channel.LinkedListBaseAddress;
                case ChannelRegisters.FlagClear:
                    return 0;
                case ChannelRegisters.Status:
                    return channel.Status;
                case ChannelRegisters.Control:
                    return channel.Control;
                case ChannelRegisters.Transfer1:
                    return secure ? channel.Transfer1
                        : channel.Transfer1 & ~TransferSecurityMask;
                case ChannelRegisters.Transfer2:
                    return channel.Transfer2;
                case ChannelRegisters.Block1:
                    return channel.Block1;
                case ChannelRegisters.SourceAddress:
                    return channel.SourceAddress;
                case ChannelRegisters.DestinationAddress:
                    return channel.DestinationAddress;
                case ChannelRegisters.LinkedListAddress:
                    return channel.LinkedListAddress;
                default:
                    UnsupportedRegisterAccessCount++;
                    return 0;
                }
            }

            private void WriteChannel(int index, long offset, uint value,
                bool secure, bool privileged)
            {
                var channel = channels[index];
                switch((ChannelRegisters)offset)
                {
                case ChannelRegisters.FlagClear:
                    channel.Status &= ~(value & EventFlags);
                    UpdateOutputs();
                    return;
                case ChannelRegisters.Status:
                    UnsupportedRegisterAccessCount++;
                    return;
                case ChannelRegisters.Control:
                    WriteControl(index, value);
                    return;
                default:
                    break;
                }

                if((channel.Control & ControlEnable) != 0)
                {
                    InvalidProgrammingSequenceCount++;
                    return;
                }

                switch((ChannelRegisters)offset)
                {
                case ChannelRegisters.LinkedListBaseAddress:
                    if(!privileged)
                    {
                        RecordPrivilegeViolation();
                        return;
                    }
                    channel.LinkedListBaseAddress = value
                        & LinkedListBaseAddressMask;
                    break;
                case ChannelRegisters.Transfer1:
                    var transfer1 = value & Transfer1Mask;
                    if(!secure || !IsSecureChannel(index))
                    {
                        transfer1 &= ~TransferSecurityMask;
                    }
                    channel.Transfer1 = transfer1;
                    break;
                case ChannelRegisters.Transfer2:
                    channel.Transfer2 = value & Transfer2Mask;
                    break;
                case ChannelRegisters.Block1:
                    channel.Block1 = value & BlockBytesMask;
                    break;
                case ChannelRegisters.SourceAddress:
                    channel.SourceAddress = value;
                    break;
                case ChannelRegisters.DestinationAddress:
                    channel.DestinationAddress = value;
                    break;
                case ChannelRegisters.LinkedListAddress:
                    channel.LinkedListAddress = value
                        & LinkedListAddressMask;
                    break;
                default:
                    UnsupportedRegisterAccessCount++;
                    break;
                }
            }

            private void WriteControl(int index, uint value)
            {
                var channel = channels[index];
                var wasEnabled = (channel.Control & ControlEnable) != 0;

                if((value & ControlReset) != 0)
                {
                    var steady = (channel.Status & StatusIdle) != 0
                        && (!wasEnabled
                            || ((channel.Control & ControlSuspend) != 0
                                && (channel.Status & StatusSuspended) != 0));
                    if(!steady)
                    {
                        InvalidProgrammingSequenceCount++;
                        return;
                    }
                    var retained = (wasEnabled ? channel.Control : value)
                        & ControlStoredMask
                        & ~(ControlEnable | ControlSuspend);
                    operations[index].Cancel();
                    if(activeExecutingChannel == index)
                    {
                        activeExecutingChannel = -1;
                    }
                    channel.Control = retained;
                    channel.Status = (channel.Status & EventFlags)
                        | StatusIdle;
                    channel.BlockExecutionActive = false;
                    channel.RequestLatched = false;
                    channel.OriginalBlockSize = 0;
                    channel.HalfReported = false;
                    channel.RequiresResetAfterDataError = false;
                    if(wasEnabled)
                    {
                        AbortCount++;
                    }
                    UpdateOutputs();
                    return;
                }

                if(wasEnabled)
                {
                    var previousSuspend = (channel.Control
                        & ControlSuspend) != 0;
                    channel.Control = (channel.Control
                        & ~(InterruptEnableMask | ControlSuspend))
                        | (value & (InterruptEnableMask | ControlSuspend));
                    var suspended = (channel.Control
                        & ControlSuspend) != 0;
                    if(suspended && !previousSuspend
                        && !operations[index].Busy)
                    {
                        CompleteSuspension(channel);
                    }
                    else if(!suspended && previousSuspend)
                    {
                        channel.Status &= ~StatusIdle;
                        ResumeChannel(index);
                    }
                    UpdateOutputs();
                    return;
                }

                channel.Control = value & ControlStoredMask;
                if((channel.Control & ControlEnable) != 0)
                {
                    EnableChannel(index);
                }
                UpdateOutputs();
            }

            private void EnableChannel(int index)
            {
                var channel = channels[index];
                channel.OriginalBlockSize = channel.Block1 & BlockBytesMask;
                channel.HalfReported = false;
                channel.BlockExecutionActive = false;
                channel.RequestLatched = false;

                if(channel.RequiresResetAfterDataError)
                {
                    InvalidProgrammingSequenceCount++;
                    FailChannel(channel, StatusUserSettingError);
                    return;
                }
                if(!ValidateChannel(index, out var error))
                {
                    FailChannel(channel, error);
                    return;
                }

                channel.Status &= ~StatusIdle;
                if((channel.Transfer2 & TransferSoftwareRequest) != 0)
                {
                    channel.BlockExecutionActive = true;
                    TryScheduleSingle(index);
                    return;
                }

                var request = (int)(channel.Transfer2
                    & TransferRequestSelectionMask);
                if(requestLevels[request])
                {
                    ServiceRequest(request);
                }
            }

            private bool ValidateChannel(int index, out uint error)
            {
                var channel = channels[index];
                error = StatusUserSettingError;
                var sourceWidthCode = (int)(channel.Transfer1
                    & TransferSourceWidthMask);
                var destinationWidthCode = (int)((channel.Transfer1
                    & TransferDestinationWidthMask)
                    >> TransferDestinationWidthShift);
                var blockBytes = channel.Block1 & BlockBytesMask;

                if(sourceWidthCode == 3 || destinationWidthCode == 3)
                {
                    return false;
                }
                var sourceWidth = 1U << sourceWidthCode;
                var destinationWidth = 1U << destinationWidthCode;
                if(blockBytes == 0
                    || (blockBytes % sourceWidth) != 0
                    || (channel.SourceAddress % sourceWidth) != 0
                    || (channel.DestinationAddress % destinationWidth) != 0)
                {
                    return false;
                }

                if(channel.LinkedListAddress != 0)
                {
                    RejectedLinkedListCount++;
                    error = StatusUpdateLinkError;
                    return false;
                }

                var triggerPolarity = (channel.Transfer2
                    & TransferTriggerPolarityMask)
                    >> TransferTriggerPolarityShift;
                if(triggerPolarity == 1 || triggerPolarity == 2)
                {
                    RejectedTriggerCount++;
                    return false;
                }

                if((channel.Transfer2 & TransferSoftwareRequest) == 0)
                {
                    var request = (int)(channel.Transfer2
                        & TransferRequestSelectionMask);
                    if((request == Lptim1UpdateRequestValue
                        || request == Lptim3UpdateRequestValue)
                        && (channel.Transfer2 & TransferBlockRequest) == 0)
                    {
                        UnsupportedRequestProtocolCount++;
                        return false;
                    }
                }

                if(!ValidateAddress(channel.SourceAddress, sourceWidth,
                    (channel.Transfer1 & TransferSourceSecure) != 0)
                    || !ValidateAddress(channel.DestinationAddress,
                        destinationWidth,
                        (channel.Transfer1 & TransferDestinationSecure) != 0))
                {
                    error = StatusDataTransferError;
                    return false;
                }
                return true;
            }

            private void ServiceRequest(int request)
            {
                var candidates = new int[ChannelCountValue];
                var count = 0;
                for(var candidateIndex = 0;
                    candidateIndex < ChannelCountValue; candidateIndex++)
                {
                    var channel = channels[candidateIndex];
                    if((channel.Control & ControlEnable) == 0
                        || (channel.Control & ControlSuspend) != 0
                        || (channel.Transfer2 & TransferSoftwareRequest) != 0
                        || (channel.Transfer2
                            & TransferRequestSelectionMask) != (uint)request)
                    {
                        continue;
                    }
                    candidates[count++] = candidateIndex;
                }
                if(count == 0)
                {
                    return;
                }

                if(request > HighestMappedRequestValue)
                {
                    UnsupportedRequestCount++;
                    for(var candidate = 0; candidate < count; candidate++)
                    {
                        FailChannel(channels[candidates[candidate]],
                            StatusUserSettingError);
                    }
                    return;
                }

                if(count > 1)
                {
                    RejectedArbitrationCount++;
                    for(var candidate = 0; candidate < count; candidate++)
                    {
                        FailChannel(channels[candidates[candidate]],
                            StatusUserSettingError);
                    }
                    return;
                }

                var index = candidates[0];
                var selected = channels[index];
                selected.RequestLatched = true;
                if((selected.Control & ControlSuspend) != 0)
                {
                    UpdateOutputs();
                    return;
                }
                selected.BlockExecutionActive = (selected.Transfer2
                    & TransferBlockRequest) != 0;
                TryScheduleSingle(index);
            }

            private bool TryScheduleSingle(int index)
            {
                var channel = channels[index];
                if((channel.Control & ControlEnable) == 0
                    || (channel.Control & ControlSuspend) != 0
                    || operations[index].Busy)
                {
                    return false;
                }
                if(activeExecutingChannel >= 0
                    && activeExecutingChannel != index)
                {
                    RejectedArbitrationCount++;
                    FailChannel(channel, StatusUserSettingError);
                    return false;
                }

                activeExecutingChannel = index;
                channel.RequestLatched = false;
                TimingApproximationCount++;
                operations[index].Start(MinimumSingleHclkCycles);
                UpdateOutputs();
                return true;
            }

            private void OnSingleBoundary(int index)
            {
                var channel = channels[index];
                if((channel.Control & ControlEnable) == 0)
                {
                    ReleaseExecution(index);
                    return;
                }

                if(!ExecuteSingle(channel))
                {
                    ReleaseExecution(index);
                    UpdateOutputs();
                    return;
                }

                if((channel.Block1 & BlockBytesMask) == 0)
                {
                    CompleteBlock(index);
                    return;
                }

                if((channel.Control & ControlSuspend) != 0)
                {
                    CompleteSuspension(channel);
                    ReleaseExecution(index);
                    UpdateOutputs();
                    return;
                }

                if(channel.BlockExecutionActive)
                {
                    operations[index].Start(MinimumSingleHclkCycles);
                    TimingApproximationCount++;
                }
                else
                {
                    ReleaseExecution(index);
                }
                UpdateOutputs();
            }

            private bool ExecuteSingle(Channel channel)
            {
                var sourceWidthCode = (int)(channel.Transfer1
                    & TransferSourceWidthMask);
                var destinationWidthCode = (int)((channel.Transfer1
                    & TransferDestinationWidthMask)
                    >> TransferDestinationWidthShift);
                var sourceWidth = 1U << sourceWidthCode;
                var destinationWidth = 1U << destinationWidthCode;
                var sourceSecure = (channel.Transfer1
                    & TransferSourceSecure) != 0;
                var destinationSecure = (channel.Transfer1
                    & TransferDestinationSecure) != 0;

                if(!ValidateAddress(channel.SourceAddress, sourceWidth,
                    sourceSecure)
                    || !ValidateAddress(channel.DestinationAddress,
                        destinationWidth, destinationSecure))
                {
                    FailChannel(channel, StatusDataTransferError);
                    return false;
                }

                try
                {
                    var sourceValue = ReadBus(channel.SourceAddress,
                        sourceWidth);
                    var destinationValue = TransformData(sourceValue,
                        sourceWidth, destinationWidth,
                        (channel.Transfer1 & TransferPaddingMode) != 0);
                    WriteBus(channel.DestinationAddress, destinationWidth,
                        destinationValue);
                }
                catch(Exception exception)
                {
                    BusErrorCount++;
                    owner.Log(LogLevel.Warning,
                        "LPDMA1 SystemBus transfer failed: {0}",
                        exception.Message);
                    FailChannel(channel, StatusDataTransferError);
                    return false;
                }

                if((privilegedConfiguration
                    & (1U << Array.IndexOf(channels, channel))) != 0)
                {
                    // Renode's generic bus request API has no independent
                    // HPROT privilege attribute.  The register-side access
                    // checks are exact; master privilege is diagnosed here.
                    PrivilegeAttributeApproximationCount++;
                }

                if((channel.Transfer1 & TransferSourceIncrement) != 0)
                {
                    channel.SourceAddress += sourceWidth;
                }
                if((channel.Transfer1 & TransferDestinationIncrement) != 0)
                {
                    channel.DestinationAddress += destinationWidth;
                }
                var remaining = (channel.Block1 & BlockBytesMask)
                    - sourceWidth;
                channel.Block1 = remaining;
                CompletedSingleCount++;

                var transferred = channel.OriginalBlockSize - remaining;
                var halfPoint = (channel.OriginalBlockSize + 1U) / 2U;
                if(!channel.HalfReported && transferred >= halfPoint)
                {
                    channel.Status |= StatusHalfTransfer;
                    channel.HalfReported = true;
                }
                return true;
            }

            private void CompleteBlock(int index)
            {
                var channel = channels[index];
                channel.Status |= StatusTransferComplete | StatusIdle;
                channel.Control &= ~(ControlEnable | ControlSuspend);
                channel.BlockExecutionActive = false;
                channel.RequestLatched = false;
                CompletedBlockCount++;
                TransferCompletes[index].Blink();
                ReleaseExecution(index);
                UpdateOutputs();
            }

            private void CompleteSuspension(Channel channel)
            {
                if((channel.Status & StatusSuspended) == 0)
                {
                    CompletedSuspensionCount++;
                }
                channel.Status |= StatusSuspended | StatusIdle;
            }

            private void ResumeChannel(int index)
            {
                var channel = channels[index];
                if((channel.Control & ControlEnable) == 0)
                {
                    return;
                }
                if(channel.BlockExecutionActive
                    || (channel.Transfer2 & TransferSoftwareRequest) != 0
                    || channel.RequestLatched)
                {
                    TryScheduleSingle(index);
                    return;
                }
                var request = (int)(channel.Transfer2
                    & TransferRequestSelectionMask);
                if(requestLevels[request])
                {
                    ServiceRequest(request);
                }
            }

            private void ReleaseExecution(int index)
            {
                if(activeExecutingChannel == index)
                {
                    activeExecutingChannel = -1;
                }
            }

            private void FailChannel(Channel channel, uint flag)
            {
                var index = Array.IndexOf(channels, channel);
                if(index >= 0)
                {
                    operations[index].Cancel();
                    ReleaseExecution(index);
                }
                channel.Control &= ~(ControlEnable | ControlSuspend);
                channel.Status |= flag | StatusIdle;
                channel.BlockExecutionActive = false;
                channel.RequestLatched = false;
                if(flag == StatusDataTransferError)
                {
                    channel.RequiresResetAfterDataError = true;
                }
                UpdateOutputs();
            }

            private bool ValidateAddress(uint address, uint width,
                bool secureTransfer)
            {
                var last = (ulong)address + width - 1U;
                var inNonSecureSram4 = address >= Sram4NonSecureBase
                    && last < Sram4NonSecureBase + Sram4SizeValue;
                var inSecureSram4 = address >= Sram4SecureBase
                    && last < Sram4SecureBase + Sram4SizeValue;
                var inPeripheral = address >= 0x40000000U
                    && last <= 0x5FFFFFFFUL;
                if(!inNonSecureSram4 && !inSecureSram4 && !inPeripheral)
                {
                    InvalidAddressCount++;
                    return false;
                }

                var secureAddress = inSecureSram4
                    || (address >= 0x50000000U && address <= 0x5FFFFFFFU);
                if(secureAddress != secureTransfer)
                {
                    InvalidAddressCount++;
                    return false;
                }

                try
                {
                    var startMapping = bus.WhatIsAt(address, owner);
                    var endMapping = bus.WhatIsAt(last, owner);
                    if(startMapping == null || endMapping == null)
                    {
                        InvalidAddressCount++;
                        return false;
                    }
                }
                catch(Exception)
                {
                    InvalidAddressCount++;
                    return false;
                }
                return true;
            }

            private uint ReadBus(uint address, uint width)
            {
                switch(width)
                {
                case 1:
                    return bus.ReadByte(address, owner);
                case 2:
                    return bus.ReadWord(address, owner);
                case 4:
                    return bus.ReadDoubleWord(address, owner);
                default:
                    throw new ArgumentOutOfRangeException(nameof(width));
                }
            }

            private void WriteBus(uint address, uint width, uint value)
            {
                switch(width)
                {
                case 1:
                    bus.WriteByte(address, (byte)value, owner);
                    break;
                case 2:
                    bus.WriteWord(address, (ushort)value, owner);
                    break;
                case 4:
                    bus.WriteDoubleWord(address, value, owner);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(width));
                }
            }

            private static uint TransformData(uint value, uint sourceWidth,
                uint destinationWidth, bool paddingMode)
            {
                var sourceBits = (int)(sourceWidth * 8U);
                var destinationBits = (int)(destinationWidth * 8U);
                var sourceMask = sourceBits == 32
                    ? UInt32.MaxValue : (1U << sourceBits) - 1U;
                value &= sourceMask;
                if(destinationWidth == sourceWidth)
                {
                    return value;
                }
                if(destinationWidth > sourceWidth)
                {
                    if(!paddingMode
                        || (value & (1U << (sourceBits - 1))) == 0)
                    {
                        return value;
                    }
                    return value | ~sourceMask;
                }

                var destinationMask = destinationBits == 32
                    ? UInt32.MaxValue : (1U << destinationBits) - 1U;
                if(!paddingMode)
                {
                    return value & destinationMask;
                }
                return (value >> (sourceBits - destinationBits))
                    & destinationMask;
            }

            private void WriteSecureConfiguration(uint value, bool secure,
                bool privileged)
            {
                if(!secure)
                {
                    RecordSecurityViolation();
                    return;
                }
                if(!privileged)
                {
                    RecordPrivilegeViolation();
                    return;
                }
                var writable = GetConfigurationWritableMask();
                var old = secureConfiguration;
                secureConfiguration = (secureConfiguration & ~writable)
                    | (value & writable);
                var becameNonSecure = old & ~secureConfiguration;
                for(var index = 0; index < ChannelCountValue; index++)
                {
                    if((becameNonSecure & (1U << index)) != 0)
                    {
                        channels[index].Transfer1
                            &= ~TransferSecurityMask;
                    }
                }
                UpdateOutputs();
            }

            private void WritePrivilegedConfiguration(uint value,
                bool secure, bool privileged)
            {
                if(!privileged)
                {
                    RecordPrivilegeViolation();
                    return;
                }
                var writable = GetConfigurationWritableMask();
                if(!secure)
                {
                    writable &= ~secureConfiguration;
                }
                privilegedConfiguration =
                    (privilegedConfiguration & ~writable)
                    | (value & writable);
            }

            private void WriteConfigurationLock(uint value, bool secure,
                bool privileged)
            {
                if(!secure)
                {
                    RecordSecurityViolation();
                    return;
                }
                if(!privileged)
                {
                    RecordPrivilegeViolation();
                    return;
                }
                if(!TrustZoneEnabled)
                {
                    InvalidProgrammingSequenceCount++;
                    return;
                }
                configurationLock |= value & ChannelMask;
            }

            private uint GetConfigurationWritableMask()
            {
                uint enabled = 0;
                for(var index = 0; index < ChannelCountValue; index++)
                {
                    if((channels[index].Control & ControlEnable) != 0)
                    {
                        enabled |= 1U << index;
                    }
                }
                return ~(configurationLock | enabled) & ChannelMask;
            }

            private uint GetMaskedInterruptStatus(bool secure,
                bool callerPrivileged)
            {
                uint result = 0;
                for(var index = 0; index < ChannelCountValue; index++)
                {
                    if(IsSecureChannel(index) != secure)
                    {
                        continue;
                    }
                    if(!callerPrivileged
                        && (privilegedConfiguration
                            & (1U << index)) != 0)
                    {
                        continue;
                    }
                    if(IsInterruptAsserted(channels[index]))
                    {
                        result |= 1U << index;
                    }
                }
                return result;
            }

            private bool CanAccessChannel(int index, bool secure,
                bool privileged)
            {
                if(IsSecureChannel(index) && !secure)
                {
                    RecordSecurityViolation();
                    return false;
                }
                if((privilegedConfiguration & (1U << index)) != 0
                    && !privileged)
                {
                    RecordPrivilegeViolation();
                    return false;
                }
                return true;
            }

            private bool IsSecureChannel(int index)
            {
                return (secureConfiguration & (1U << index)) != 0;
            }

            private void RecordSecurityViolation()
            {
                SecurityViolationCount++;
                SecurityIllegalAccess.Blink();
            }

            private void RecordPrivilegeViolation()
            {
                PrivilegeViolationCount++;
                PrivilegeIllegalAccess.Blink();
            }

            private void UpdateOutputs()
            {
                var clockRequested = false;
                for(var index = 0; index < ChannelCountValue; index++)
                {
                    var channel = channels[index];
                    IRQs[index].Set(IsInterruptAsserted(channel));
                    if(operations[index].Busy
                        || channel.RequestLatched
                        || IsInterruptAsserted(channel)
                        || ((channel.Control & ControlEnable) != 0
                            && (channel.Control & ControlSuspend) == 0
                            && (channel.Transfer2
                                & TransferSoftwareRequest) != 0))
                    {
                        clockRequested = true;
                    }
                }
                ClockRequest.Set(clockRequested);
            }

            private static bool IsInterruptAsserted(Channel channel)
            {
                return (channel.Status & channel.Control & EventFlags) != 0;
            }

            private static bool IsValidOffset(long offset)
            {
                return offset >= 0 && offset < RegisterWindowSize
                    && (offset & 3) == 0;
            }

            private static bool TryDecodeChannelOffset(long offset,
                out int index, out long channelOffset)
            {
                var relative = offset - ChannelBase;
                if(relative < 0)
                {
                    index = -1;
                    channelOffset = -1;
                    return false;
                }
                index = (int)(relative / ChannelStride);
                channelOffset = relative % ChannelStride;
                return index >= 0 && index < ChannelCountValue;
            }

            private static void ResetFullChannel(Channel channel)
            {
                channel.LinkedListBaseAddress = 0;
                channel.Status = StatusIdle;
                channel.Control = 0;
                channel.Transfer1 = 0;
                channel.Transfer2 = 0;
                channel.Block1 = 0;
                channel.SourceAddress = 0;
                channel.DestinationAddress = 0;
                channel.LinkedListAddress = 0;
                channel.OriginalBlockSize = 0;
                channel.HalfReported = false;
                channel.BlockExecutionActive = false;
                channel.RequestLatched = false;
                channel.RequiresResetAfterDataError = false;
            }

            private readonly object locker = new object();
            private readonly STM32U5_LPDMA1 owner;
            private readonly IBusController bus;
            private readonly Channel[] channels =
                new Channel[ChannelCountValue];
            private readonly HclkOperation[] operations =
                new HclkOperation[ChannelCountValue];
            private readonly bool[] requestLevels =
                new bool[RequestCountValue];
            private uint secureConfiguration;
            private uint privilegedConfiguration;
            private uint configurationLock;
            private int activeExecutingChannel;
            private ulong hclkFrequency;
            private bool clockEnabled;
            private bool resetAsserted;

            private const uint ChannelMask = 0xFU;
            private const long ChannelBase = 0x50;
            private const ulong MinimumSingleHclkCycles = 2;
            private const uint LinkedListBaseAddressMask = 0xFFFF0000U;
            private const uint LinkedListAddressMask = 0xF801FFFCU;
            private const uint BlockBytesMask = 0xFFFFU;

            private const uint StatusIdle = 1U << 0;
            private const uint StatusTransferComplete = 1U << 8;
            private const uint StatusHalfTransfer = 1U << 9;
            private const uint StatusDataTransferError = 1U << 10;
            private const uint StatusUpdateLinkError = 1U << 11;
            private const uint StatusUserSettingError = 1U << 12;
            private const uint StatusSuspended = 1U << 13;

            private const uint ControlEnable = 1U << 0;
            private const uint ControlReset = 1U << 1;
            private const uint ControlSuspend = 1U << 2;
            private const uint InterruptEnableMask = EventFlags;

            private const uint TransferSourceWidthMask = 3U;
            private const uint TransferSourceIncrement = 1U << 3;
            private const uint TransferPaddingMode = 1U << 11;
            private const uint TransferSourceSecure = 1U << 15;
            private const int TransferDestinationWidthShift = 16;
            private const uint TransferDestinationWidthMask = 3U << 16;
            private const uint TransferDestinationIncrement = 1U << 19;
            private const uint TransferDestinationSecure = 1U << 31;
            private const uint TransferSecurityMask = TransferSourceSecure
                | TransferDestinationSecure;

            private const uint TransferRequestSelectionMask = 0x1FU;
            private const uint TransferSoftwareRequest = 1U << 9;
            private const uint TransferBlockRequest = 1U << 11;
            private const int TransferTriggerPolarityShift = 24;
            private const uint TransferTriggerPolarityMask = 3U << 24;

            private sealed class Channel
            {
                public uint LinkedListBaseAddress;
                public uint Status;
                public uint Control;
                public uint Transfer1;
                public uint Transfer2;
                public uint Block1;
                public uint SourceAddress;
                public uint DestinationAddress;
                public uint LinkedListAddress;
                public uint OriginalBlockSize;
                public bool HalfReported;
                public bool BlockExecutionActive;
                public bool RequestLatched;
                public bool RequiresResetAfterDataError;
            }

            private sealed class HclkOperation
            {
                public HclkOperation(PhysicalState parent, IMachine machine,
                    IPeripheral owner, string name, Action completion)
                {
                    this.parent = parent;
                    this.completion = completion;
                    timer = new LimitTimer(machine.ClockSource,
                        frequency: parent.hclkFrequency == 0
                            ? 1UL : parent.hclkFrequency,
                        owner: owner,
                        localName: name,
                        limit: UInt64.MaxValue,
                        direction: Direction.Ascending,
                        enabled: false,
                        workMode: WorkMode.OneShot,
                        eventEnabled: true,
                        autoUpdate: false);
                    timer.LimitReached += OnCompleted;
                }

                public bool Busy => busy;

                public void Start(ulong cycles)
                {
                    busy = true;
                    timer.Limit = cycles;
                    timer.ResetValue();
                    timer.Enabled = parent.clockEnabled
                        && !parent.resetAsserted
                        && parent.hclkFrequency != 0;
                }

                public void Cancel()
                {
                    busy = false;
                    timer.Enabled = false;
                    timer.ClearInterrupt();
                    timer.ResetValue();
                }

                public void SetClockEnabled(bool enabled)
                {
                    if(busy)
                    {
                        timer.Enabled = enabled;
                    }
                }

                public void UpdateFrequency(ulong frequency)
                {
                    if(frequency != 0)
                    {
                        timer.Frequency = frequency;
                    }
                }

                private void OnCompleted()
                {
                    lock(parent.locker)
                    {
                        timer.Enabled = false;
                        timer.ClearInterrupt();
                        if(!busy)
                        {
                            return;
                        }
                        busy = false;
                        completion();
                    }
                }

                private readonly PhysicalState parent;
                private readonly LimitTimer timer;
                private readonly Action completion;
                private bool busy;
            }

            private enum GlobalRegisters : long
            {
                SecureConfiguration = 0x00,
                PrivilegedConfiguration = 0x04,
                ConfigurationLock = 0x08,
                NonSecureMaskedInterruptStatus = 0x0C,
                SecureMaskedInterruptStatus = 0x10,
            }

            private enum ChannelRegisters : long
            {
                LinkedListBaseAddress = 0x00,
                FlagClear = 0x0C,
                Status = 0x10,
                Control = 0x14,
                Transfer1 = 0x40,
                Transfer2 = 0x44,
                Block1 = 0x48,
                SourceAddress = 0x4C,
                DestinationAddress = 0x50,
                LinkedListAddress = 0x7C,
            }
        }
    }
}
