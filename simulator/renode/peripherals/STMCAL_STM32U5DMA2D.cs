// STM32U575 Chrom-ART Accelerator (DMA2D) behavioral model.
//
// Sources: RM0456 Rev 7 chapter 19, STM32U575 CMSIS-SVD 2.2 and
// stm32u575xx.h.  One physical state is shared by secure/non-secure aliases.
// Every accepted pixel fetch and store crosses Renode's real SystemBus; no
// firmware state, framebuffer shadow or host-wall-clock shortcut exists.
//
// Timing boundary: RM0456 publishes the programmable AMTCR dead time as a
// guaranteed minimum HCLK gap between AHB transactions, but does not publish
// bus-matrix arbitration, burst formation, FIFO fill, PFC/blender pipeline or
// target wait-state cycles.  The model advances one pixel (or CLUT entry) at a
// virtual-HCLK lower-bound made of one logical cycle per required master
// transaction plus the exact programmed dead-time gaps.  The approximation is
// counted and IsCycleAccurate is deliberately false.

using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_DMA2D : IBytePeripheral, IWordPeripheral,
        IDoubleWordPeripheral, IKnownSize, IGPIOReceiver,
        ISTM32U5HClockConsumer
    {
        public STM32U5_DMA2D(IMachine machine,
            bool secureAlias = true,
            bool privilegedAccess = true,
            ulong hclkFrequency = 160000000,
            bool clockEnabled = false,
            STM32U5_DMA2D sharedDma2d = null,
            ISTM32U5HClockProvider clockProvider = null,
            STM32U5_GTZC_TZSC accessController = null,
            STM32U5_GTZC_TZIC violationController = null)
        {
            if(machine == null) throw new ArgumentNullException(nameof(machine));
            this.secureAlias = secureAlias;
            this.privilegedAccess = privilegedAccess;
            sysbus = machine.GetSystemBus(this);
            if(sharedDma2d != null)
            {
                if(clockProvider != null || accessController != null
                    || violationController != null)
                {
                    throw new ConstructionException(
                        "Only the physical STM32U575 DMA2D frontend may own "
                        + "clock or GTZC links");
                }
                state = sharedDma2d.state;
                return;
            }
            if(accessController != null && accessController.Instance != 1)
            {
                throw new ConstructionException(
                    "STM32U575 DMA2D protection belongs to GTZC1");
            }
            if(violationController != null
                && violationController.Instance != 1)
            {
                throw new ConstructionException(
                    "STM32U575 DMA2D illegal-access event belongs to GTZC1");
            }
            var initialHclk = clockProvider == null
                ? hclkFrequency : clockProvider.GetHClockFrequency();
            state = new PhysicalState(machine, this, initialHclk,
                clockEnabled, accessController, violationController);
            if(clockProvider != null) clockProvider.RegisterHClockConsumer(this);
        }

        public byte ReadByte(long offset)
        {
            GetTransactionAttributes(out var secure, out var privileged);
            return (byte)state.Read(offset, AccessWidth.Byte, secure,
                privileged);
        }

        public ushort ReadWord(long offset)
        {
            GetTransactionAttributes(out var secure, out var privileged);
            return (ushort)state.Read(offset, AccessWidth.Word, secure,
                privileged);
        }

        public uint ReadDoubleWord(long offset)
        {
            GetTransactionAttributes(out var secure, out var privileged);
            return state.Read(offset, AccessWidth.DoubleWord, secure,
                privileged);
        }

        public void WriteByte(long offset, byte value)
        {
            GetTransactionAttributes(out var secure, out var privileged);
            state.Write(offset, value, AccessWidth.Byte, secure, privileged);
        }

        public void WriteWord(long offset, ushort value)
        {
            GetTransactionAttributes(out var secure, out var privileged);
            state.Write(offset, value, AccessWidth.Word, secure, privileged);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            GetTransactionAttributes(out var secure, out var privileged);
            state.Write(offset, value, AccessWidth.DoubleWord, secure,
                privileged);
        }

        public void Reset() => state.Reset();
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
            default:
                state.RecordUnsupportedSignal();
                break;
            }
        }

        public void SetClockEnabled(bool enabled) =>
            state.SetClockEnabled(enabled);
        public void SetReset(bool asserted) => state.SetReset(asserted);
        public void SetHClockFrequency(ulong frequency) =>
            state.SetHClockFrequency(frequency);
        void ISTM32U5HClockConsumer.UpdateHClockFrequency(ulong frequency) =>
            state.SetHClockFrequency(frequency);

        public GPIO IRQ => state.IRQ;
        public GPIO TransferComplete => state.TransferComplete;
        public GPIO ClutTransferComplete => state.ClutTransferComplete;
        public GPIO TransferWatermark => state.TransferWatermark;

        public bool SecureAlias => secureAlias;
        public bool ClockEnabled => state.ClockEnabled;
        public bool ResetAsserted => state.ResetAsserted;
        public bool Busy => state.Busy;
        public bool Suspended => state.Suspended;
        public ulong HclkFrequency => state.HclkFrequency;
        public ulong ScheduledHclkCycles => state.ScheduledHclkCycles;
        public ulong TotalLowerBoundHclkCycles =>
            state.TotalLowerBoundHclkCycles;
        public ulong MasterTransactionCount => state.MasterTransactionCount;
        public ulong CompletedPixelCount => state.CompletedPixelCount;
        public ulong CompletedTransferCount => state.CompletedTransferCount;
        public ulong CompletedClutLoadCount => state.CompletedClutLoadCount;
        public ulong AbortCount => state.AbortCount;
        public ulong ConfigurationErrorCount => state.ConfigurationErrorCount;
        public ulong TransferErrorCount => state.TransferErrorCount;
        public ulong ClutAccessErrorCount => state.ClutAccessErrorCount;
        public ulong ActiveWriteIgnoredCount => state.ActiveWriteIgnoredCount;
        public ulong ReservedBitWriteCount => state.ReservedBitWriteCount;
        public ulong UnsupportedAccessCount => state.UnsupportedAccessCount;
        public ulong UnsupportedSignalCount => state.UnsupportedSignalCount;
        public ulong ClockGatedAccessCount => state.ClockGatedAccessCount;
        public ulong IllegalRegisterAccessCount =>
            state.IllegalRegisterAccessCount;
        public ulong TimingApproximationCount => state.TimingApproximationCount;
        public ulong BusArbitrationApproximationCount =>
            state.BusArbitrationApproximationCount;
        public ulong AhbBurstApproximationCount =>
            state.BusArbitrationApproximationCount;
        public ulong InternalPipelineApproximationCount =>
            state.TimingApproximationCount;
        public ulong PackedNibbleReadModifyWriteCount =>
            state.PackedNibbleReadModifyWriteCount;

        public long Size => RegisterWindowSize;
        public ulong ExpectedNonSecureBase => 0x4002B000UL;
        public ulong ExpectedSecureBase => 0x5002B000UL;
        public int IrqNumber => 118;
        public long RccResetOffset => 0x60;
        public uint RccResetMask => 1U << 18;
        public long RccEnableOffset => 0x88;
        public uint RccEnableMask => 1U << 18;
        public long RccSleepEnableOffset => 0xB0;
        public uint RccSleepEnableMask => 1U << 18;
        public int ClockEnableInput => ClockEnableInputValue;
        public int ResetInput => ResetInputValue;
        public long GtzcSecurityConfigurationOffset => 0x18;
        public long GtzcPrivilegeConfigurationOffset => 0x28;
        public long GtzcInterruptEnableOffset => 0x08;
        public long GtzcInterruptStatusOffset => 0x18;
        public long GtzcInterruptClearOffset => 0x28;
        public uint GtzcAttributeMask => 1U << 5;
        public int GtzcAttributeInput => GtzcDma2dEventInput;
        public int GtzcIllegalAccessEventInput => GtzcDma2dEventInput;
        public int InputFormatCount => 11;
        public int OutputFormatCount => 5;
        public int OperatingModeCount => 6;
        public int ClutEntryCount => 256;
        public bool ClutResetValueSpecified => false;
        public bool SupportsM2M => true;
        public bool SupportsM2MPfc => true;
        public bool SupportsM2MBlend => true;
        public bool SupportsR2M => true;
        public bool SupportsFixedColorBlendModes => true;
        public bool SupportsAutomaticClutLoad => true;
        public bool SupportsByteWordDoubleWordRegisters => true;
        public bool UsesRealSystemBus => true;
        public bool UsesVirtualTime => true;
        public bool ProductionTriggersAvailable => false;
        public bool TimingIsPartial => true;
        public bool ModelsAhbBurstFormation => false;
        public bool ModelsTargetWaitStates => false;
        public bool ModelsRegisterFirewall => true;
        public bool ModelsMasterSecurityAttributes => false;
        public bool AccessControlConnected => state.AccessControlConnected;
        public bool IsCycleAccurate => false;
        public string TimingBoundary =>
            "virtual HCLK lower bound: one logical cycle per modeled layer fetch/store plus AMTCR.DT gaps between those modeled accesses; silicon burst packing, FIFO/PFC pipeline, target wait states and matrix arbitration are unpublished";
        public string SecurityBoundary =>
            "GTZC1 SECCFGR3/PRIVCFGR3 bit 5 dynamically protects register "
            + "frontends and rejected accesses latch TZIC1 event 69 "
            + "(IER3/SR3/FCR3 bit 5); Renode SystemBus does not attach an "
            + "Arm security attribute to DMA2D master calls";
        public string TriggerBoundary =>
            "IRQ118 is present on U575; dma2d_tc/dma2d_ctc/dma2d_tw GPDMA trigger interconnects are documented as U59x/5Ax-only and must not be wired on U575";

        private enum AccessWidth
        {
            Byte = 1,
            Word = 2,
            DoubleWord = 4,
        }

        private void GetTransactionAttributes(out bool secure,
            out bool privileged)
        {
            if(sysbus.TryGetCurrentContextState<CortexM.ContextState>(
                out _, out var context))
            {
                secure = (bool)context.AttributionSecure;
                privileged = (bool)context.Privileged;
                return;
            }
            secure = secureAlias;
            privileged = privilegedAccess;
        }

        private readonly IBusController sysbus;
        private readonly PhysicalState state;
        private readonly bool secureAlias;
        private readonly bool privilegedAccess;
        private const int ClockEnableInputValue = 0;
        private const int ResetInputValue = 1;
        // GTZC1 CFGR3/TZIC register index 2, DMA2D bit 5.
        private const int GtzcDma2dEventInput = 2 * 32 + 5;
        private const long RegisterWindowSize = 0xC00;

        private sealed class PhysicalState
        {
            public PhysicalState(IMachine machine, STM32U5_DMA2D owner,
                ulong hclkFrequency, bool clockEnabled,
                STM32U5_GTZC_TZSC accessController,
                STM32U5_GTZC_TZIC violationController)
            {
                if(hclkFrequency == 0)
                    throw new ConstructionException("DMA2D HCLK must be non-zero");
                bus = machine.GetSystemBus(owner);
                this.owner = owner;
                this.accessController = accessController;
                this.violationController = violationController;
                HclkFrequency = hclkFrequency;
                ClockEnabled = clockEnabled;
                IRQ = new GPIO();
                TransferComplete = new GPIO();
                ClutTransferComplete = new GPIO();
                TransferWatermark = new GPIO();
                operationTimer = new LimitTimer(machine.ClockSource,
                    frequency: hclkFrequency,
                    owner: owner,
                    localName: "stm32u5Dma2dOperation",
                    limit: UInt64.MaxValue,
                    direction: Direction.Ascending,
                    enabled: false,
                    workMode: WorkMode.OneShot,
                    eventEnabled: true,
                    autoUpdate: false);
                operationTimer.LimitReached += OnOperationBoundary;
                Reset();
            }

            public uint Read(long offset, AccessWidth width, bool secure,
                bool privileged)
            {
                lock(locker)
                {
                    if(!AuthorizeRegisterAccessLocked(secure, privileged))
                    {
                        return 0;
                    }
                    if(!BusAccessibleLocked())
                    {
                        ClockGatedAccessCount++;
                        return 0;
                    }
                    if(!ValidateAccess(offset, width, out var aligned,
                        out var shift, out var accessMask))
                    {
                        UnsupportedAccessCount++;
                        return 0;
                    }
                    uint value;
                    if(IsClutOffset(aligned))
                    {
                        if(width != AccessWidth.DoubleWord || shift != 0)
                        {
                            UnsupportedAccessCount++;
                            return 0;
                        }
                        value = ReadClutLocked(aligned);
                    }
                    else
                    {
                        value = ReadRegisterLocked(aligned);
                    }
                    return (value & accessMask) >> shift;
                }
            }

            public void Write(long offset, uint value, AccessWidth width,
                bool secure, bool privileged)
            {
                lock(locker)
                {
                    if(!AuthorizeRegisterAccessLocked(secure, privileged))
                    {
                        return;
                    }
                    if(!BusAccessibleLocked())
                    {
                        ClockGatedAccessCount++;
                        return;
                    }
                    if(!ValidateAccess(offset, width, out var aligned,
                        out var shift, out var accessMask))
                    {
                        UnsupportedAccessCount++;
                        return;
                    }
                    var shiftedValue = (value << shift) & accessMask;
                    if(IsClutOffset(aligned))
                    {
                        if(width != AccessWidth.DoubleWord || shift != 0)
                        {
                            UnsupportedAccessCount++;
                            return;
                        }
                        WriteClutLocked(aligned, shiftedValue);
                        return;
                    }
                    WriteRegisterLocked(aligned, shiftedValue, accessMask);
                }
            }

            public void Reset()
            {
                lock(locker)
                {
                    ResetAsserted = false;
                    ResetRegistersLocked();
                    ConfigurationErrorCount = 0;
                    TransferErrorCount = 0;
                    ClutAccessErrorCount = 0;
                    ActiveWriteIgnoredCount = 0;
                    ReservedBitWriteCount = 0;
                    UnsupportedAccessCount = 0;
                    UnsupportedSignalCount = 0;
                    ClockGatedAccessCount = 0;
                    IllegalRegisterAccessCount = 0;
                    TimingApproximationCount = 0;
                    BusArbitrationApproximationCount = 0;
                    PackedNibbleReadModifyWriteCount = 0;
                    MasterTransactionCount = 0;
                    CompletedPixelCount = 0;
                    CompletedTransferCount = 0;
                    CompletedClutLoadCount = 0;
                    AbortCount = 0;
                    TotalLowerBoundHclkCycles = 0;
                }
            }

            public void SetClockEnabled(bool enabled)
            {
                lock(locker)
                {
                    ClockEnabled = enabled;
                    UpdateTimerEnableLocked();
                }
            }

            public void SetReset(bool asserted)
            {
                lock(locker)
                {
                    if(asserted == ResetAsserted) return;
                    if(asserted)
                    {
                        ResetRegistersLocked();
                        ResetAsserted = true;
                    }
                    else
                    {
                        ResetAsserted = false;
                    }
                    UpdateTimerEnableLocked();
                }
            }

            public void SetHClockFrequency(ulong frequency)
            {
                if(frequency == 0)
                    throw new ConstructionException("DMA2D HCLK must be non-zero");
                lock(locker)
                {
                    HclkFrequency = frequency;
                    operationTimer.Frequency = frequency;
                }
            }

            public void RecordUnsupportedSignal()
            {
                lock(locker) { UnsupportedSignalCount++; }
            }

            public readonly GPIO IRQ;
            public readonly GPIO TransferComplete;
            public readonly GPIO ClutTransferComplete;
            public readonly GPIO TransferWatermark;
            public bool ClockEnabled { get; private set; }
            public bool ResetAsserted { get; private set; }
            public bool Busy => operationKind != OperationKind.None;
            public bool Suspended => Busy && (control & ControlSuspend) != 0;
            public ulong HclkFrequency { get; private set; }
            public ulong ScheduledHclkCycles { get; private set; }
            public ulong TotalLowerBoundHclkCycles { get; private set; }
            public ulong MasterTransactionCount { get; private set; }
            public ulong CompletedPixelCount { get; private set; }
            public ulong CompletedTransferCount { get; private set; }
            public ulong CompletedClutLoadCount { get; private set; }
            public ulong AbortCount { get; private set; }
            public ulong ConfigurationErrorCount { get; private set; }
            public ulong TransferErrorCount { get; private set; }
            public ulong ClutAccessErrorCount { get; private set; }
            public ulong ActiveWriteIgnoredCount { get; private set; }
            public ulong ReservedBitWriteCount { get; private set; }
            public ulong UnsupportedAccessCount { get; private set; }
            public ulong UnsupportedSignalCount { get; private set; }
            public ulong ClockGatedAccessCount { get; private set; }
            public ulong IllegalRegisterAccessCount { get; private set; }
            public ulong TimingApproximationCount { get; private set; }
            public ulong BusArbitrationApproximationCount { get; private set; }
            public ulong PackedNibbleReadModifyWriteCount { get; private set; }
            public bool AccessControlConnected => accessController != null;

            private bool AuthorizeRegisterAccessLocked(bool secure,
                bool privileged)
            {
                if(accessController == null
                    || accessController.CanAccessPeripheral(
                        GtzcDma2dEventInput, secure, privileged))
                {
                    return true;
                }
                IllegalRegisterAccessCount++;
                if(violationController != null)
                {
                    violationController.ReportIllegalAccess(
                        GtzcDma2dEventInput);
                }
                return false;
            }

            private static bool ValidateAccess(long offset, AccessWidth width,
                out long aligned, out int shift, out uint accessMask)
            {
                aligned = offset & ~3L;
                shift = (int)(offset & 3L) * 8;
                var bytes = (int)width;
                accessMask = width == AccessWidth.DoubleWord
                    ? UInt32.MaxValue
                    : ((1U << (bytes * 8)) - 1U) << shift;
                return offset >= 0 && offset + bytes <= RegisterWindowSize
                    && shift + bytes * 8 <= 32
                    && (width != AccessWidth.Word || (offset & 1L) == 0)
                    && (width != AccessWidth.DoubleWord || (offset & 3L) == 0);
            }

            private static bool IsClutOffset(long offset)
            {
                return (offset >= ForegroundClutBase
                        && offset < ForegroundClutBase + ClutBytes)
                    || (offset >= BackgroundClutBase
                        && offset < BackgroundClutBase + ClutBytes);
            }

            private uint ReadClutLocked(long offset)
            {
                if(Busy)
                {
                    RecordClutAccessErrorLocked();
                    return 0;
                }
                var foreground = offset < BackgroundClutBase;
                var index = (int)((offset - (foreground
                    ? ForegroundClutBase : BackgroundClutBase)) / 4);
                return foreground ? foregroundClut[index]
                    : backgroundClut[index];
            }

            private void WriteClutLocked(long offset, uint value)
            {
                if(Busy)
                {
                    RecordClutAccessErrorLocked();
                    return;
                }
                var foreground = offset < BackgroundClutBase;
                var index = (int)((offset - (foreground
                    ? ForegroundClutBase : BackgroundClutBase)) / 4);
                if(foreground) foregroundClut[index] = value;
                else backgroundClut[index] = value;
            }

            private uint ReadRegisterLocked(long offset)
            {
                switch(offset)
                {
                case ControlOffset: return control;
                case InterruptStatusOffset: return interruptStatus;
                case InterruptClearOffset: return 0;
                case ForegroundAddressOffset: return foregroundAddress;
                case ForegroundLineOffset: return foregroundLineOffset;
                case BackgroundAddressOffset: return backgroundAddress;
                case BackgroundLineOffset: return backgroundLineOffset;
                case ForegroundPfcOffset: return foregroundPfc;
                case ForegroundColorOffset: return foregroundColor;
                case BackgroundPfcOffset: return backgroundPfc;
                case BackgroundColorOffset: return backgroundColor;
                case ForegroundClutAddressOffset: return foregroundClutAddress;
                case BackgroundClutAddressOffset: return backgroundClutAddress;
                case OutputPfcOffset: return outputPfc;
                case OutputColorOffset:
                    return outputColor & OutputColorMaskLocked();
                case OutputAddressOffset: return outputAddress;
                case OutputLineOffset: return outputLineOffset;
                case NumberOfLinesOffset: return numberOfLines;
                case LineWatermarkOffset: return lineWatermark;
                case AhbMasterTimerOffset: return ahbMasterTimer;
                default:
                    UnsupportedAccessCount++;
                    return 0;
                }
            }

            private void WriteRegisterLocked(long offset, uint value,
                uint accessMask)
            {
                switch(offset)
                {
                case ControlOffset:
                    WriteControlLocked(value, accessMask);
                    return;
                case InterruptStatusOffset:
                    UnsupportedAccessCount++;
                    return;
                case InterruptClearOffset:
                    CountReservedBits(value, accessMask, InterruptFlagMask);
                    interruptStatus &= ~(value & accessMask
                        & InterruptFlagMask);
                    UpdateIrqLocked();
                    return;
                case AhbMasterTimerOffset:
                    CountReservedBits(value, accessMask, AhbMasterTimerMask);
                    ahbMasterTimer = Merge(ahbMasterTimer, value,
                        accessMask & AhbMasterTimerMask);
                    return;
                case ForegroundPfcOffset:
                    WritePfcLocked(true, value, accessMask);
                    return;
                case BackgroundPfcOffset:
                    WritePfcLocked(false, value, accessMask);
                    return;
                }

                if(Busy)
                {
                    ActiveWriteIgnoredCount++;
                    return;
                }
                switch(offset)
                {
                case ForegroundAddressOffset:
                    foregroundAddress = Merge(foregroundAddress, value,
                        accessMask);
                    break;
                case ForegroundLineOffset:
                    WriteMasked(ref foregroundLineOffset, value, accessMask,
                        LineOffsetMask);
                    break;
                case BackgroundAddressOffset:
                    backgroundAddress = Merge(backgroundAddress, value,
                        accessMask);
                    break;
                case BackgroundLineOffset:
                    WriteMasked(ref backgroundLineOffset, value, accessMask,
                        LineOffsetMask);
                    break;
                case ForegroundColorOffset:
                    WriteMasked(ref foregroundColor, value, accessMask,
                        ColorMask);
                    break;
                case BackgroundColorOffset:
                    WriteMasked(ref backgroundColor, value, accessMask,
                        ColorMask);
                    break;
                case ForegroundClutAddressOffset:
                    foregroundClutAddress = Merge(foregroundClutAddress,
                        value, accessMask);
                    break;
                case BackgroundClutAddressOffset:
                    backgroundClutAddress = Merge(backgroundClutAddress,
                        value, accessMask);
                    break;
                case OutputPfcOffset:
                    WriteMasked(ref outputPfc, value, accessMask,
                        OutputPfcMask);
                    break;
                case OutputColorOffset:
                    var outputColorMask = OutputColorMaskLocked();
                    CountReservedBits(value, accessMask, outputColorMask);
                    outputColor = Merge(outputColor, value,
                        accessMask & outputColorMask);
                    break;
                case OutputAddressOffset:
                    outputAddress = Merge(outputAddress, value, accessMask);
                    break;
                case OutputLineOffset:
                    WriteMasked(ref outputLineOffset, value, accessMask,
                        LineOffsetMask);
                    break;
                case NumberOfLinesOffset:
                    WriteMasked(ref numberOfLines, value, accessMask,
                        NumberOfLinesMask);
                    break;
                case LineWatermarkOffset:
                    WriteMasked(ref lineWatermark, value, accessMask,
                        LineWatermarkMask);
                    break;
                default:
                    UnsupportedAccessCount++;
                    break;
                }
            }

            private void WriteControlLocked(uint value, uint accessMask)
            {
                CountReservedBits(value, accessMask, ControlMask);
                var interruptMask = accessMask & ControlInterruptEnableMask;
                control = Merge(control, value, interruptMask);
                if(!Busy)
                {
                    var configMask = accessMask
                        & (ControlModeMask | ControlLineOffsetMode);
                    control = Merge(control, value, configMask);
                }
                else if((accessMask
                    & (ControlModeMask | ControlLineOffsetMode)) != 0)
                {
                    ActiveWriteIgnoredCount++;
                }

                if((accessMask & ControlSuspend) != 0 && Busy)
                {
                    if((value & ControlSuspend) != 0)
                        control |= ControlSuspend;
                    else control &= ~ControlSuspend;
                    UpdateTimerEnableLocked();
                }
                if((accessMask & ControlAbort) != 0
                    && (value & ControlAbort) != 0 && Busy)
                {
                    AbortLocked();
                }
                if((accessMask & ControlStart) != 0
                    && (value & ControlStart) != 0)
                {
                    StartDataTransferLocked();
                }
                UpdateIrqLocked();
            }

            private void WritePfcLocked(bool foreground, uint value,
                uint accessMask)
            {
                CountReservedBits(value, accessMask, PfcMask);
                var startRequested = (accessMask & PfcStart) != 0
                    && (value & PfcStart) != 0;
                var storedMask = accessMask & PfcStoredMask;
                if(Busy)
                {
                    var startAlreadySet = foreground
                        ? (foregroundPfc & PfcStart) != 0
                        : (backgroundPfc & PfcStart) != 0;
                    if(startRequested && !startAlreadySet)
                    {
                        SetFlagLocked(FlagConfigurationError);
                        ConfigurationErrorCount++;
                    }
                    if(storedMask != 0) ActiveWriteIgnoredCount++;
                    return;
                }
                if(foreground)
                    foregroundPfc = Merge(foregroundPfc, value, storedMask);
                else backgroundPfc = Merge(backgroundPfc, value, storedMask);
                if(startRequested) StartClutLoadLocked(foreground);
            }

            private void WriteMasked(ref uint register, uint value,
                uint accessMask, uint writableMask)
            {
                CountReservedBits(value, accessMask, writableMask);
                register = Merge(register, value,
                    accessMask & writableMask);
            }

            private static uint Merge(uint oldValue, uint value, uint mask)
            {
                return (oldValue & ~mask) | (value & mask);
            }

            private void CountReservedBits(uint value, uint accessMask,
                uint writableMask)
            {
                if((value & accessMask & ~writableMask) != 0)
                    ReservedBitWriteCount++;
            }

            private void StartDataTransferLocked()
            {
                if(Busy)
                {
                    SetFlagLocked(FlagConfigurationError);
                    ConfigurationErrorCount++;
                    return;
                }
                if(!ValidateDataConfigurationLocked())
                {
                    control &= ~(ControlStart | ControlSuspend);
                    SetFlagLocked(FlagConfigurationError);
                    ConfigurationErrorCount++;
                    return;
                }
                operationKind = OperationKind.Data;
                currentLine = 0;
                currentPixel = 0;
                firstMasterAccess = true;
                control |= ControlStart;
                control &= ~ControlSuspend;
                ScheduleNextDataPixelLocked();
            }

            private void StartClutLoadLocked(bool foreground)
            {
                if(Busy)
                {
                    SetFlagLocked(FlagConfigurationError);
                    ConfigurationErrorCount++;
                    return;
                }
                var pfc = foreground ? foregroundPfc : backgroundPfc;
                var address = foreground ? foregroundClutAddress
                    : backgroundClutAddress;
                var rgb888 = (pfc & PfcClutColorMode) != 0;
                if(!rgb888 && (address & 3U) != 0)
                {
                    SetFlagLocked(FlagConfigurationError);
                    ConfigurationErrorCount++;
                    return;
                }
                operationKind = foreground ? OperationKind.ForegroundClut
                    : OperationKind.BackgroundClut;
                currentClutEntry = 0;
                clutEntriesToLoad = ((pfc & PfcClutSizeMask) >> 8) + 1U;
                firstMasterAccess = true;
                if(foreground) foregroundPfc |= PfcStart;
                else backgroundPfc |= PfcStart;
                ScheduleMasterGroupLocked(1);
                TimingApproximationCount++;
                BusArbitrationApproximationCount++;
            }

            private bool ValidateDataConfigurationLocked()
            {
                var mode = ModeLocked();
                var pixels = PixelsPerLineLocked();
                var lines = LinesLocked();
                if(mode > ModeFixedBackground || pixels == 0 || lines == 0)
                    return false;
                var usesForeground = mode == ModeMemoryToMemory
                    || mode == ModePfc || mode == ModeBlend
                    || mode == ModeFixedBackground;
                var usesBackground = mode == ModeBlend
                    || mode == ModeFixedForeground;
                var foregroundFormat = (int)(foregroundPfc & PfcColorModeMask);
                var backgroundFormat = (int)(backgroundPfc & PfcColorModeMask);
                var outputFormat = (int)(outputPfc & OutputColorModeMask);
                if(usesForeground
                    && !ValidateInputFormatLocked(foregroundFormat,
                        foregroundPfc, foregroundAddress,
                        foregroundLineOffset, pixels)) return false;
                if(usesBackground
                    && !ValidateInputFormatLocked(backgroundFormat,
                        backgroundPfc, backgroundAddress,
                        backgroundLineOffset, pixels)) return false;
                if(mode != ModeMemoryToMemory && outputFormat > FormatArgb4444)
                    return false;
                var effectiveOutputFormat = mode == ModeMemoryToMemory
                    ? foregroundFormat : outputFormat;
                if(!IsAddressAligned(outputAddress, effectiveOutputFormat))
                    return false;
                if((outputPfc & OutputByteSwap) != 0)
                {
                    if((pixels & 1U) != 0 || (outputAddress & 1U) != 0
                        || (OutputLineOffsetBytesLocked(
                            effectiveOutputFormat) & 1U) != 0) return false;
                }
                return true;
            }

            private bool ValidateInputFormatLocked(int format, uint pfc,
                uint address, uint lineOffset, uint pixels)
            {
                if(format < 0 || format > FormatA4) return false;
                if(((pfc & PfcAlphaModeMask) >> 16) == 3) return false;
                if(!IsAddressAligned(address, format)) return false;
                if(IsNibbleFormat(format))
                {
                    if((pixels & 1U) != 0) return false;
                    if((control & ControlLineOffsetMode) == 0
                        && (lineOffset & 1U) != 0) return false;
                }
                return true;
            }

            private static bool IsAddressAligned(uint address, int format)
            {
                var bytes = BytesPerWholePixel(format);
                if(bytes == 4) return (address & 3U) == 0;
                if(bytes == 2) return (address & 1U) == 0;
                return true;
            }

            private void ScheduleNextDataPixelLocked()
            {
                var accesses = LogicalAccessesForMode(ModeLocked());
                ScheduleMasterGroupLocked(accesses);
                TimingApproximationCount++;
                BusArbitrationApproximationCount++;
            }

            private void ScheduleMasterGroupLocked(uint accesses)
            {
                var cycles = (ulong)accesses;
                if((ahbMasterTimer & AhbDeadTimeEnable) != 0)
                {
                    var deadTime = (ulong)((ahbMasterTimer
                        & AhbDeadTimeMask) >> 8);
                    var gaps = (ulong)accesses - (firstMasterAccess ? 1UL : 0UL);
                    cycles += deadTime * gaps;
                }
                firstMasterAccess = false;
                ScheduledHclkCycles = Math.Max(1UL, cycles);
                TotalLowerBoundHclkCycles += ScheduledHclkCycles;
                MasterTransactionCount += accesses;
                operationTimer.Frequency = HclkFrequency;
                operationTimer.Limit = ScheduledHclkCycles;
                operationTimer.ResetValue();
                operationTimer.Enabled = ClockEnabled && !ResetAsserted
                    && !Suspended;
            }

            private void OnOperationBoundary()
            {
                lock(locker)
                {
                    if(operationKind == OperationKind.Data)
                    {
                        ProcessDataPixelLocked();
                    }
                    else if(operationKind == OperationKind.ForegroundClut
                        || operationKind == OperationKind.BackgroundClut)
                    {
                        ProcessClutEntryLocked();
                    }
                }
            }

            private void ProcessDataPixelLocked()
            {
                if(!TryProcessPixelLocked())
                {
                    FailTransferLocked();
                    return;
                }
                CompletedPixelCount++;
                currentPixel++;
                if(currentPixel >= PixelsPerLineLocked())
                {
                    currentPixel = 0;
                    currentLine++;
                    if(currentLine == (lineWatermark & 0xFFFFU))
                    {
                        SetFlagLocked(FlagTransferWatermark);
                        TransferWatermark.Blink();
                    }
                }
                if(currentLine >= LinesLocked())
                {
                    operationKind = OperationKind.None;
                    control &= ~(ControlStart | ControlSuspend | ControlAbort);
                    ScheduledHclkCycles = 0;
                    SetFlagLocked(FlagTransferComplete);
                    CompletedTransferCount++;
                    TransferComplete.Blink();
                    UpdateTimerEnableLocked();
                    return;
                }
                ScheduleNextDataPixelLocked();
            }

            private bool TryProcessPixelLocked()
            {
                var mode = ModeLocked();
                if(mode == ModeMemoryToMemory)
                    return CopyRawForegroundPixelLocked();

                Pixel output;
                if(mode == ModeRegisterToMemory)
                {
                    output = DecodeOutputColorLocked();
                }
                else if(mode == ModePfc)
                {
                    if(!TryReadInputPixelLocked(true, out output)) return false;
                }
                else
                {
                    Pixel foreground;
                    Pixel background;
                    if(mode == ModeFixedForeground)
                    {
                        foreground = FixedColorPixel(foregroundColor,
                            foregroundPfc);
                    }
                    else if(!TryReadInputPixelLocked(true, out foreground))
                    {
                        return false;
                    }
                    if(mode == ModeFixedBackground)
                    {
                        background = FixedColorPixel(backgroundColor,
                            backgroundPfc);
                    }
                    else if(!TryReadInputPixelLocked(false, out background))
                    {
                        return false;
                    }
                    output = Blend(foreground, background);
                }
                ApplyOutputOptions(ref output);
                return TryWriteOutputPixelLocked(output,
                    (int)(outputPfc & OutputColorModeMask));
            }

            private bool CopyRawForegroundPixelLocked()
            {
                var format = (int)(foregroundPfc & PfcColorModeMask);
                var source = InputPixelAddressLocked(true, format,
                    out var sourceNibble);
                var destination = OutputPixelAddressLocked(format,
                    out var destinationNibble);
                if(IsNibbleFormat(format))
                {
                    destination = ApplyOutputByteSwapAddressLocked(destination);
                    if(!TryReadByte(source, out var sourceByte)
                        || !TryReadByte(destination, out var destinationByte))
                        return false;
                    var nibble = sourceNibble == 0
                        ? (uint)sourceByte & 0xFU : (uint)sourceByte >> 4;
                    var result = destinationNibble == 0
                        ? (byte)((destinationByte & 0xF0U) | nibble)
                        : (byte)((destinationByte & 0x0FU) | (nibble << 4));
                    if(!TryWriteByte(destination, result)) return false;
                    PackedNibbleReadModifyWriteCount++;
                    return true;
                }
                var bytes = BytesPerWholePixel(format);
                var raw = new byte[bytes];
                for(var index = 0; index < bytes; index++)
                {
                    if(!TryReadByte(source + (uint)index, out raw[index]))
                        return false;
                }
                return TryWriteByteStreamLocked(destination, raw);
            }

            private bool TryReadInputPixelLocked(bool foreground,
                out Pixel pixel)
            {
                var pfc = foreground ? foregroundPfc : backgroundPfc;
                var format = (int)(pfc & PfcColorModeMask);
                var address = InputPixelAddressLocked(foreground, format,
                    out var nibble);
                pixel = new Pixel();
                uint raw;
                switch(format)
                {
                case FormatArgb8888:
                    if(!TryReadLittleEndian(address, 4, out raw)) return false;
                    pixel = Pixel.FromArgb(raw);
                    break;
                case FormatRgb888:
                    if(!TryReadLittleEndian(address, 3, out raw)) return false;
                    pixel = new Pixel(0xFF, (byte)(raw >> 16),
                        (byte)(raw >> 8), (byte)raw);
                    break;
                case FormatRgb565:
                    if(!TryReadLittleEndian(address, 2, out raw)) return false;
                    pixel = new Pixel(0xFF,
                        Expand5((raw >> 11) & 0x1F),
                        Expand6((raw >> 5) & 0x3F),
                        Expand5(raw & 0x1F));
                    break;
                case FormatArgb1555:
                    if(!TryReadLittleEndian(address, 2, out raw)) return false;
                    pixel = new Pixel((raw & 0x8000) != 0
                            ? (byte)0xFF : (byte)0,
                        Expand5((raw >> 10) & 0x1F),
                        Expand5((raw >> 5) & 0x1F),
                        Expand5(raw & 0x1F));
                    break;
                case FormatArgb4444:
                    if(!TryReadLittleEndian(address, 2, out raw)) return false;
                    pixel = new Pixel(Expand4((raw >> 12) & 0xF),
                        Expand4((raw >> 8) & 0xF),
                        Expand4((raw >> 4) & 0xF),
                        Expand4(raw & 0xF));
                    break;
                case FormatL8:
                    if(!TryReadByte(address, out var l8)) return false;
                    pixel = Pixel.FromArgb((foreground
                        ? foregroundClut[l8] : backgroundClut[l8]));
                    break;
                case FormatAl44:
                    if(!TryReadByte(address, out var al44)) return false;
                    pixel = Pixel.FromArgb((foreground
                        ? foregroundClut[al44 & 0xF]
                        : backgroundClut[al44 & 0xF]));
                    pixel.A = Expand4((uint)(al44 >> 4));
                    break;
                case FormatAl88:
                    if(!TryReadLittleEndian(address, 2, out raw)) return false;
                    var index = (byte)raw;
                    pixel = Pixel.FromArgb((foreground
                        ? foregroundClut[index] : backgroundClut[index]));
                    pixel.A = (byte)(raw >> 8);
                    break;
                case FormatL4:
                    if(!TryReadByte(address, out var l4)) return false;
                    var l4Index = nibble == 0 ? l4 & 0xF : l4 >> 4;
                    pixel = Pixel.FromArgb((foreground
                        ? foregroundClut[l4Index]
                        : backgroundClut[l4Index]));
                    break;
                case FormatA8:
                    if(!TryReadByte(address, out var a8)) return false;
                    pixel = Pixel.FromColor(a8, foreground
                        ? foregroundColor : backgroundColor);
                    break;
                case FormatA4:
                    if(!TryReadByte(address, out var a4)) return false;
                    pixel = Pixel.FromColor(Expand4(nibble == 0
                        ? (uint)(a4 & 0xF) : (uint)(a4 >> 4)), foreground
                        ? foregroundColor : backgroundColor);
                    break;
                default:
                    return false;
                }
                ApplyInputPfc(ref pixel, pfc);
                return true;
            }

            private static void ApplyInputPfc(ref Pixel pixel, uint pfc)
            {
                var fixedAlpha = (byte)(pfc >> 24);
                if((pfc & PfcAlphaInvert) != 0)
                {
                    pixel.A = (byte)(0xFF - pixel.A);
                    fixedAlpha = (byte)(0xFF - fixedAlpha);
                }
                var alphaMode = (pfc & PfcAlphaModeMask) >> 16;
                if(alphaMode == 1) pixel.A = fixedAlpha;
                else if(alphaMode == 2)
                    pixel.A = (byte)((pixel.A * fixedAlpha) / 255U);
                if((pfc & PfcRedBlueSwap) != 0)
                {
                    var temporary = pixel.R;
                    pixel.R = pixel.B;
                    pixel.B = temporary;
                }
            }

            private static Pixel FixedColorPixel(uint color, uint pfc)
            {
                var pixel = Pixel.FromColor(0xFF, color);
                ApplyInputPfc(ref pixel, pfc);
                return pixel;
            }

            private Pixel DecodeOutputColorLocked()
            {
                Pixel pixel;
                switch((int)(outputPfc & OutputColorModeMask))
                {
                case FormatArgb8888:
                    pixel = Pixel.FromArgb(outputColor);
                    break;
                case FormatRgb888:
                    pixel = new Pixel(0xFF, (byte)(outputColor >> 16),
                        (byte)(outputColor >> 8), (byte)outputColor);
                    break;
                case FormatRgb565:
                    pixel = new Pixel(0xFF,
                        Expand5((outputColor >> 11) & 0x1F),
                        Expand6((outputColor >> 5) & 0x3F),
                        Expand5(outputColor & 0x1F));
                    break;
                case FormatArgb1555:
                    pixel = new Pixel((outputColor & 0x8000) != 0
                            ? (byte)0xFF : (byte)0,
                        Expand5((outputColor >> 10) & 0x1F),
                        Expand5((outputColor >> 5) & 0x1F),
                        Expand5(outputColor & 0x1F));
                    break;
                default:
                    pixel = new Pixel(Expand4((outputColor >> 12) & 0xF),
                        Expand4((outputColor >> 8) & 0xF),
                        Expand4((outputColor >> 4) & 0xF),
                        Expand4(outputColor & 0xF));
                    break;
                }
                return pixel;
            }

            private static Pixel Blend(Pixel foreground, Pixel background)
            {
                var alphaMult = (uint)foreground.A * background.A / 255U;
                var alphaOut = (uint)foreground.A + background.A - alphaMult;
                if(alphaOut == 0) return new Pixel(0, 0, 0, 0);
                return new Pixel((byte)alphaOut,
                    BlendChannel(foreground.R, foreground.A, background.R,
                        background.A, alphaMult, alphaOut),
                    BlendChannel(foreground.G, foreground.A, background.G,
                        background.A, alphaMult, alphaOut),
                    BlendChannel(foreground.B, foreground.A, background.B,
                        background.A, alphaMult, alphaOut));
            }

            private static byte BlendChannel(byte foreground,
                uint foregroundAlpha, byte background, uint backgroundAlpha,
                uint alphaMult, uint alphaOut)
            {
                var numerator = (uint)foreground * foregroundAlpha
                    + (uint)background * backgroundAlpha
                    - (uint)background * alphaMult;
                return (byte)(numerator / alphaOut);
            }

            private void ApplyOutputOptions(ref Pixel pixel)
            {
                if((outputPfc & OutputAlphaInvert) != 0)
                    pixel.A = (byte)(0xFF - pixel.A);
                if((outputPfc & OutputRedBlueSwap) != 0)
                {
                    var temporary = pixel.R;
                    pixel.R = pixel.B;
                    pixel.B = temporary;
                }
            }

            private bool TryWriteOutputPixelLocked(Pixel pixel, int format)
            {
                var address = OutputPixelAddressLocked(format, out _);
                byte[] data;
                switch(format)
                {
                case FormatArgb8888:
                    data = new[] { pixel.B, pixel.G, pixel.R, pixel.A };
                    break;
                case FormatRgb888:
                    data = new[] { pixel.B, pixel.G, pixel.R };
                    break;
                case FormatRgb565:
                    var rgb565 = (ushort)(((pixel.R >> 3) << 11)
                        | ((pixel.G >> 2) << 5) | (pixel.B >> 3));
                    data = new[] { (byte)rgb565, (byte)(rgb565 >> 8) };
                    break;
                case FormatArgb1555:
                    var argb1555 = (ushort)(((pixel.A >> 7) << 15)
                        | ((pixel.R >> 3) << 10) | ((pixel.G >> 3) << 5)
                        | (pixel.B >> 3));
                    data = new[] { (byte)argb1555, (byte)(argb1555 >> 8) };
                    break;
                case FormatArgb4444:
                    var argb4444 = (ushort)(((pixel.A >> 4) << 12)
                        | ((pixel.R >> 4) << 8) | ((pixel.G >> 4) << 4)
                        | (pixel.B >> 4));
                    data = new[] { (byte)argb4444, (byte)(argb4444 >> 8) };
                    break;
                default:
                    return false;
                }
                return TryWriteByteStreamLocked(address, data);
            }

            private bool TryWriteByteStreamLocked(uint address, byte[] data)
            {
                var lineBase = OutputLineBaseLocked();
                if(address < lineBase) return false;
                var firstStreamOffset = address - lineBase;
                for(var index = 0; index < data.Length; index++)
                {
                    var streamOffset = firstStreamOffset + (uint)index;
                    var targetOffset = (outputPfc & OutputByteSwap) != 0
                        ? (streamOffset ^ 1U) : streamOffset;
                    if(!TryWriteByte(lineBase + targetOffset, data[index]))
                        return false;
                }
                return true;
            }

            private uint ApplyOutputByteSwapAddressLocked(uint address)
            {
                if((outputPfc & OutputByteSwap) == 0) return address;
                var lineBase = OutputLineBaseLocked();
                if(address < lineBase) return UInt32.MaxValue;
                return AddAddress(lineBase, (address - lineBase) ^ 1U);
            }

            private uint InputPixelAddressLocked(bool foreground, int format,
                out int nibble)
            {
                var baseAddress = foreground ? foregroundAddress
                    : backgroundAddress;
                var lineOffset = foreground ? foregroundLineOffset
                    : backgroundLineOffset;
                var stride = BytesForPixels(PixelsPerLineLocked(), format)
                    + InputLineOffsetBytesLocked(lineOffset, format);
                var pixelOffset = PixelByteOffset(currentPixel, format);
                nibble = IsNibbleFormat(format) ? (int)(currentPixel & 1U) : 0;
                return AddAddress(baseAddress,
                    (ulong)currentLine * stride + pixelOffset);
            }

            private uint OutputPixelAddressLocked(int format, out int nibble)
            {
                var lineBase = OutputLineBaseLocked();
                var pixelOffset = PixelByteOffset(currentPixel, format);
                nibble = IsNibbleFormat(format) ? (int)(currentPixel & 1U) : 0;
                return AddAddress(lineBase, pixelOffset);
            }

            private uint OutputLineBaseLocked()
            {
                var format = ModeLocked() == ModeMemoryToMemory
                    ? (int)(foregroundPfc & PfcColorModeMask)
                    : (int)(outputPfc & OutputColorModeMask);
                var stride = BytesForPixels(PixelsPerLineLocked(), format)
                    + OutputLineOffsetBytesLocked(format);
                return AddAddress(outputAddress, (ulong)currentLine * stride);
            }

            private uint InputLineOffsetBytesLocked(uint offset, int format)
            {
                return (control & ControlLineOffsetMode) != 0
                    ? offset & 0xFFFFU : BytesForPixels(offset & 0x3FFFU, format);
            }

            private uint OutputLineOffsetBytesLocked(int format)
            {
                return (control & ControlLineOffsetMode) != 0
                    ? outputLineOffset & 0xFFFFU
                    : BytesForPixels(outputLineOffset & 0x3FFFU, format);
            }

            private static uint AddAddress(uint address, ulong offset)
            {
                var result = (ulong)address + offset;
                return result <= UInt32.MaxValue ? (uint)result : UInt32.MaxValue;
            }

            private bool TryReadLittleEndian(uint address, int bytes,
                out uint value)
            {
                value = 0;
                for(var index = 0; index < bytes; index++)
                {
                    if(!TryReadByte(address + (uint)index, out var item))
                        return false;
                    value |= (uint)item << (8 * index);
                }
                return true;
            }

            private bool TryReadByte(uint address, out byte value)
            {
                value = 0;
                if(!IsMapped(address, 1)) return false;
                try
                {
                    value = bus.ReadByte(address, owner);
                    return true;
                }
                catch(Exception)
                {
                    return false;
                }
            }

            private bool TryWriteByte(uint address, byte value)
            {
                if(!IsMapped(address, 1)) return false;
                try
                {
                    bus.WriteByte(address, value, owner);
                    return true;
                }
                catch(Exception)
                {
                    return false;
                }
            }

            private bool IsMapped(uint address, uint width)
            {
                try
                {
                    return bus.WhatIsAt(address, owner) != null
                        && bus.WhatIsAt((ulong)address + width - 1U, owner)
                            != null;
                }
                catch(Exception)
                {
                    return false;
                }
            }

            private void ProcessClutEntryLocked()
            {
                var foreground = operationKind == OperationKind.ForegroundClut;
                var pfc = foreground ? foregroundPfc : backgroundPfc;
                var baseAddress = foreground ? foregroundClutAddress
                    : backgroundClutAddress;
                var rgb888 = (pfc & PfcClutColorMode) != 0;
                var bytes = rgb888 ? 3 : 4;
                var address = AddAddress(baseAddress,
                    (ulong)currentClutEntry * (uint)bytes);
                if(!TryReadLittleEndian(address, bytes, out var raw))
                {
                    FailTransferLocked();
                    return;
                }
                var entry = rgb888 ? 0xFF000000U | raw : raw;
                if(foreground) foregroundClut[currentClutEntry] = entry;
                else backgroundClut[currentClutEntry] = entry;
                currentClutEntry++;
                if(currentClutEntry >= clutEntriesToLoad)
                {
                    if(foreground) foregroundPfc &= ~PfcStart;
                    else backgroundPfc &= ~PfcStart;
                    operationKind = OperationKind.None;
                    ScheduledHclkCycles = 0;
                    SetFlagLocked(FlagClutTransferComplete);
                    CompletedClutLoadCount++;
                    ClutTransferComplete.Blink();
                    UpdateTimerEnableLocked();
                    return;
                }
                ScheduleMasterGroupLocked(1);
                TimingApproximationCount++;
                BusArbitrationApproximationCount++;
            }

            private void AbortLocked()
            {
                operationTimer.Enabled = false;
                operationTimer.ResetValue();
                if(operationKind == OperationKind.ForegroundClut)
                    foregroundPfc &= ~PfcStart;
                if(operationKind == OperationKind.BackgroundClut)
                    backgroundPfc &= ~PfcStart;
                operationKind = OperationKind.None;
                control &= ~(ControlStart | ControlSuspend | ControlAbort);
                ScheduledHclkCycles = 0;
                AbortCount++;
                UpdateIrqLocked();
            }

            private void FailTransferLocked()
            {
                operationTimer.Enabled = false;
                operationTimer.ResetValue();
                if(operationKind == OperationKind.ForegroundClut)
                    foregroundPfc &= ~PfcStart;
                if(operationKind == OperationKind.BackgroundClut)
                    backgroundPfc &= ~PfcStart;
                operationKind = OperationKind.None;
                control &= ~(ControlStart | ControlSuspend | ControlAbort);
                ScheduledHclkCycles = 0;
                SetFlagLocked(FlagTransferError);
                TransferErrorCount++;
            }

            private void RecordClutAccessErrorLocked()
            {
                SetFlagLocked(FlagClutAccessError);
                ClutAccessErrorCount++;
            }

            private void SetFlagLocked(uint flag)
            {
                interruptStatus |= flag;
                UpdateIrqLocked();
            }

            private void UpdateIrqLocked()
            {
                var enables = (control >> 8) & InterruptFlagMask;
                IRQ.Set((interruptStatus & enables) != 0);
            }

            private void UpdateTimerEnableLocked()
            {
                operationTimer.Enabled = Busy && ClockEnabled
                    && !ResetAsserted && !Suspended;
            }

            private bool BusAccessibleLocked()
            {
                return ClockEnabled && !ResetAsserted;
            }

            private void ResetRegistersLocked()
            {
                operationTimer.Enabled = false;
                operationTimer.ResetValue();
                control = 0;
                interruptStatus = 0;
                foregroundAddress = 0;
                foregroundLineOffset = 0;
                backgroundAddress = 0;
                backgroundLineOffset = 0;
                foregroundPfc = 0;
                foregroundColor = 0;
                backgroundPfc = 0;
                backgroundColor = 0;
                foregroundClutAddress = 0;
                backgroundClutAddress = 0;
                outputPfc = 0;
                outputColor = 0;
                outputAddress = 0;
                outputLineOffset = 0;
                numberOfLines = 0;
                lineWatermark = 0;
                ahbMasterTimer = 0;
                Array.Clear(foregroundClut, 0, foregroundClut.Length);
                Array.Clear(backgroundClut, 0, backgroundClut.Length);
                operationKind = OperationKind.None;
                currentLine = 0;
                currentPixel = 0;
                currentClutEntry = 0;
                clutEntriesToLoad = 0;
                firstMasterAccess = true;
                ScheduledHclkCycles = 0;
                IRQ.Set(false);
                TransferComplete.Set(false);
                ClutTransferComplete.Set(false);
                TransferWatermark.Set(false);
            }

            private uint ModeLocked() => (control & ControlModeMask) >> 16;
            private uint PixelsPerLineLocked() =>
                (numberOfLines >> 16) & 0x3FFFU;
            private uint LinesLocked() => numberOfLines & 0xFFFFU;

            private static uint LogicalAccessesForMode(uint mode)
            {
                switch(mode)
                {
                case ModeRegisterToMemory: return 1;
                case ModeBlend: return 3;
                default: return 2;
                }
            }

            private static bool IsNibbleFormat(int format)
            {
                return format == FormatL4 || format == FormatA4;
            }

            private static int BytesPerWholePixel(int format)
            {
                switch(format)
                {
                case FormatArgb8888: return 4;
                case FormatRgb888: return 3;
                case FormatRgb565:
                case FormatArgb1555:
                case FormatArgb4444:
                case FormatAl88: return 2;
                case FormatL8:
                case FormatAl44:
                case FormatA8: return 1;
                case FormatL4:
                case FormatA4: return 0;
                default: return -1;
                }
            }

            private static uint BytesForPixels(uint pixels, int format)
            {
                var bytes = BytesPerWholePixel(format);
                return bytes == 0 ? (pixels + 1U) / 2U
                    : pixels * (uint)Math.Max(bytes, 0);
            }

            private static uint PixelByteOffset(uint pixel, int format)
            {
                var bytes = BytesPerWholePixel(format);
                return bytes == 0 ? pixel / 2U
                    : pixel * (uint)Math.Max(bytes, 0);
            }

            private uint OutputColorMaskLocked()
            {
                switch((int)(outputPfc & OutputColorModeMask))
                {
                case FormatArgb8888: return UInt32.MaxValue;
                case FormatRgb888: return 0x00FFFFFFU;
                case FormatRgb565:
                case FormatArgb1555:
                case FormatArgb4444: return 0x0000FFFFU;
                default: return 0;
                }
            }

            private static byte Expand4(uint value) =>
                (byte)((value << 4) | value);
            private static byte Expand5(uint value) =>
                (byte)((value << 3) | (value >> 2));
            private static byte Expand6(uint value) =>
                (byte)((value << 2) | (value >> 4));

            private struct Pixel
            {
                public Pixel(byte alpha, byte red, byte green, byte blue)
                {
                    A = alpha;
                    R = red;
                    G = green;
                    B = blue;
                }

                public static Pixel FromArgb(uint value)
                {
                    return new Pixel((byte)(value >> 24),
                        (byte)(value >> 16), (byte)(value >> 8), (byte)value);
                }

                public static Pixel FromColor(byte alpha, uint value)
                {
                    return new Pixel(alpha, (byte)(value >> 16),
                        (byte)(value >> 8), (byte)value);
                }

                public byte A;
                public byte R;
                public byte G;
                public byte B;
            }

            private enum OperationKind
            {
                None,
                Data,
                ForegroundClut,
                BackgroundClut,
            }

            private readonly object locker = new object();
            private readonly IBusController bus;
            private readonly STM32U5_DMA2D owner;
            private readonly LimitTimer operationTimer;
            private readonly STM32U5_GTZC_TZSC accessController;
            private readonly STM32U5_GTZC_TZIC violationController;
            private readonly uint[] foregroundClut = new uint[256];
            private readonly uint[] backgroundClut = new uint[256];

            private uint control;
            private uint interruptStatus;
            private uint foregroundAddress;
            private uint foregroundLineOffset;
            private uint backgroundAddress;
            private uint backgroundLineOffset;
            private uint foregroundPfc;
            private uint foregroundColor;
            private uint backgroundPfc;
            private uint backgroundColor;
            private uint foregroundClutAddress;
            private uint backgroundClutAddress;
            private uint outputPfc;
            private uint outputColor;
            private uint outputAddress;
            private uint outputLineOffset;
            private uint numberOfLines;
            private uint lineWatermark;
            private uint ahbMasterTimer;
            private OperationKind operationKind;
            private uint currentLine;
            private uint currentPixel;
            private uint currentClutEntry;
            private uint clutEntriesToLoad;
            private bool firstMasterAccess;

            private const long ControlOffset = 0x000;
            private const long InterruptStatusOffset = 0x004;
            private const long InterruptClearOffset = 0x008;
            private const long ForegroundAddressOffset = 0x00C;
            private const long ForegroundLineOffset = 0x010;
            private const long BackgroundAddressOffset = 0x014;
            private const long BackgroundLineOffset = 0x018;
            private const long ForegroundPfcOffset = 0x01C;
            private const long ForegroundColorOffset = 0x020;
            private const long BackgroundPfcOffset = 0x024;
            private const long BackgroundColorOffset = 0x028;
            private const long ForegroundClutAddressOffset = 0x02C;
            private const long BackgroundClutAddressOffset = 0x030;
            private const long OutputPfcOffset = 0x034;
            private const long OutputColorOffset = 0x038;
            private const long OutputAddressOffset = 0x03C;
            private const long OutputLineOffset = 0x040;
            private const long NumberOfLinesOffset = 0x044;
            private const long LineWatermarkOffset = 0x048;
            private const long AhbMasterTimerOffset = 0x04C;
            private const long ForegroundClutBase = 0x400;
            private const long BackgroundClutBase = 0x800;
            private const long ClutBytes = 0x400;

            private const uint ControlStart = 1U << 0;
            private const uint ControlSuspend = 1U << 1;
            private const uint ControlAbort = 1U << 2;
            private const uint ControlLineOffsetMode = 1U << 6;
            private const uint ControlInterruptEnableMask = 0x00003F00U;
            private const uint ControlModeMask = 0x00070000U;
            private const uint ControlMask = ControlStart | ControlSuspend
                | ControlAbort | ControlLineOffsetMode
                | ControlInterruptEnableMask | ControlModeMask;
            private const uint InterruptFlagMask = 0x3FU;
            private const uint FlagTransferError = 1U << 0;
            private const uint FlagTransferComplete = 1U << 1;
            private const uint FlagTransferWatermark = 1U << 2;
            private const uint FlagClutAccessError = 1U << 3;
            private const uint FlagClutTransferComplete = 1U << 4;
            private const uint FlagConfigurationError = 1U << 5;
            private const uint LineOffsetMask = 0xFFFFU;
            private const uint ColorMask = 0x00FFFFFFU;
            private const uint PfcColorModeMask = 0xFU;
            private const uint PfcClutColorMode = 1U << 4;
            private const uint PfcStart = 1U << 5;
            private const uint PfcClutSizeMask = 0xFF00U;
            private const uint PfcAlphaModeMask = 0x30000U;
            private const uint PfcAlphaInvert = 1U << 20;
            private const uint PfcRedBlueSwap = 1U << 21;
            private const uint PfcStoredMask = PfcColorModeMask
                | PfcClutColorMode | PfcClutSizeMask | PfcAlphaModeMask
                | PfcAlphaInvert | PfcRedBlueSwap | 0xFF000000U;
            private const uint PfcMask = PfcStoredMask | PfcStart;
            private const uint OutputColorModeMask = 0x7U;
            private const uint OutputByteSwap = 1U << 8;
            private const uint OutputAlphaInvert = 1U << 20;
            private const uint OutputRedBlueSwap = 1U << 21;
            private const uint OutputPfcMask = OutputColorModeMask
                | OutputByteSwap | OutputAlphaInvert | OutputRedBlueSwap;
            private const uint NumberOfLinesMask = 0x3FFFFFFFU;
            private const uint LineWatermarkMask = 0xFFFFU;
            private const uint AhbDeadTimeEnable = 1U << 0;
            private const uint AhbDeadTimeMask = 0xFF00U;
            private const uint AhbMasterTimerMask = AhbDeadTimeEnable
                | AhbDeadTimeMask;

            private const uint ModeMemoryToMemory = 0;
            private const uint ModePfc = 1;
            private const uint ModeBlend = 2;
            private const uint ModeRegisterToMemory = 3;
            private const uint ModeFixedForeground = 4;
            private const uint ModeFixedBackground = 5;

            private const int FormatArgb8888 = 0;
            private const int FormatRgb888 = 1;
            private const int FormatRgb565 = 2;
            private const int FormatArgb1555 = 3;
            private const int FormatArgb4444 = 4;
            private const int FormatL8 = 5;
            private const int FormatAl44 = 6;
            private const int FormatAl88 = 7;
            private const int FormatL4 = 8;
            private const int FormatA8 = 9;
            private const int FormatA4 = 10;
        }
    }
}
