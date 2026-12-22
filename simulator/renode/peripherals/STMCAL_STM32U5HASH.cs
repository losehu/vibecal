// STM32U575 HASH processor behavioral model.
//
// Implemented from RM0456 Rev 7 section 51 and the STM32U575 register map:
// * one physical state shared by Secure/non-secure bus registrations;
// * MD5, SHA-1, SHA2-224 and SHA2-256 normal HASH mode;
// * all four DATATYPE input transformations and bit-granular STR.NBLW;
// * the 17-word input buffer trigger, INIT/DCAL, digest aliases, SR/IMR/IRQ;
// * processing events driven by Renode virtual HCLK time (never register reads).
//
// This is deliberately behavioral-partial.  HMAC sequencing, DMA transfers and
// context restoration are not silently emulated: use is counted and cannot
// produce a successful digest/context switch.  Public RM0456 gives exact
// intermediate-block totals (66 HCLK for MD5/SHA2, 82 for SHA-1), but only a
// 1..2.5 multiplier range for final blocks.  The model charges one documented
// block total per actual compression block and therefore does not claim die-
// level or whole-chip cycle accuracy.

using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_HASH : IDoubleWordPeripheral, IKnownSize,
        IGPIOReceiver, ISTM32U5HClockConsumer
    {
        public STM32U5_HASH(IMachine machine,
            ulong hclkFrequency = 160000000,
            bool secureAlias = true,
            STM32U5_HASH sharedHash = null,
            bool clockEnabled = false,
            ISTM32U5HClockProvider clockProvider = null)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            this.secureAlias = secureAlias;
            if(sharedHash != null)
            {
                if(clockProvider != null)
                {
                    throw new ConstructionException(
                        "Only the physical STM32U5 HASH may register an RCC clock provider");
                }
                state = sharedHash.state;
                return;
            }
            if(clockProvider != null)
            {
                hclkFrequency = clockProvider.GetHClockFrequency();
            }
            if(hclkFrequency == 0)
            {
                throw new ConstructionException(
                    "STM32U5 HASH HCLK frequency must be greater than zero");
            }
            state = new HASHState(machine, this, hclkFrequency, clockEnabled);
            if(clockProvider != null)
            {
                clockProvider.RegisterHClockConsumer(this);
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset < 0 || offset >= RegisterWindowSize
                || (offset & 0x3) != 0)
            {
                state.CountUnsupportedAccess();
                this.NoisyLog("Invalid HASH read at 0x{0:X}", offset);
                return 0;
            }
            return state.Read(offset);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset < 0 || offset >= RegisterWindowSize
                || (offset & 0x3) != 0)
            {
                state.CountUnsupportedAccess();
                this.NoisyLog("Invalid HASH write at 0x{0:X}: 0x{1:X8}",
                    offset, value);
                return;
            }
            state.Write(offset, value);
        }

        public void Reset()
        {
            state.Reset();
        }

        public void OnGPIO(int number, bool value)
        {
            switch(number)
            {
            case ClockEnableInput:
                state.SetClockEnabled(value);
                break;
            case ResetInput:
                state.SetReset(value);
                break;
            default:
                state.CountUnsupportedAccess();
                this.NoisyLog("Ignoring unknown HASH input {0}", number);
                break;
            }
        }

        public void SetClockEnabled(bool enabled) =>
            state.SetClockEnabled(enabled);
        public void SetReset(bool asserted) => state.SetReset(asserted);
        public void SetHClockFrequency(ulong frequency) =>
            state.SetHClockFrequency(frequency);

        public bool GetClockEnabled() => state.ClockEnabled;
        public bool GetResetAsserted() => state.ResetAsserted;
        public ulong GetHClockFrequency() => state.HClockFrequency;
        public uint GetPendingWordCount() => state.PendingWordCount;
        public ulong GetScheduledHClockCycles() =>
            state.ScheduledHClockCycles;
        public ulong GetTotalScheduledHClockCycles() =>
            state.TotalScheduledHClockCycles;
        public ulong GetCompletedIntermediateBlockCount() =>
            state.CompletedIntermediateBlockCount;
        public ulong GetCompletedDigestCount() => state.CompletedDigestCount;
        public ulong GetHmacUnsupportedUseCount() =>
            state.HmacUnsupportedUseCount;
        public ulong GetDmaUnsupportedUseCount() =>
            state.DmaUnsupportedUseCount;
        public ulong GetContextSwapUnsupportedUseCount() =>
            state.ContextSwapUnsupportedUseCount;
        public ulong GetBusyWriteStallApproximationCount() =>
            state.BusyWriteStallApproximationCount;
        public ulong GetClockGatedAccessCount() =>
            state.ClockGatedAccessCount;
        public ulong GetUnsupportedAccessCount() =>
            state.UnsupportedAccessCount;
        public ulong GetNonByteMessageCount() => state.NonByteMessageCount;
        public ulong GetUnsupportedFeatureUseCount() =>
            state.HmacUnsupportedUseCount + state.DmaUnsupportedUseCount
            + state.ContextSwapUnsupportedUseCount
            + state.BusyWriteStallApproximationCount;

        public bool SupportsNormalHash() => true;
        public bool SupportsHmac() => false;
        public bool SupportsDmaTransferProtocol() => false;
        public bool SupportsContextSwap() => false;
        public bool UsesVirtualTime() => true;
        public bool IsCycleAccurate() => false;
        public string GetFidelityStatus() =>
            "behavioral-partial: normal HASH complete; HMAC, DMA payload "
            + "transfer and context swap unsupported; final-block latency "
            + "is bounded but not exact in public RM0456";
        public string GetProcessingTimingModel() =>
            "virtual HCLK: SHA1=82 cycles/block, MD5/SHA224/SHA256=66; "
            + "final block uses compression-block count";

        public GPIO IRQ => state.IRQ;
        public GPIO DMARequest => state.DMARequest;
        public bool SecureAlias => secureAlias;
        public long Size => RegisterWindowSize;

        void ISTM32U5HClockConsumer.UpdateHClockFrequency(ulong frequency)
        {
            state.SetHClockFrequency(frequency);
        }

        private sealed class HASHState
        {
            public HASHState(IMachine machine, IPeripheral owner,
                ulong hclkFrequency, bool clockEnabled)
            {
                this.hclkFrequency = hclkFrequency;
                this.clockEnabled = clockEnabled;
                IRQ = new GPIO();
                DMARequest = new GPIO();
                operationTimer = new LimitTimer(machine.ClockSource,
                    frequency: hclkFrequency,
                    owner: owner,
                    localName: "stm32u5HashOperation",
                    limit: UInt64.MaxValue,
                    direction: Direction.Ascending,
                    enabled: false,
                    workMode: WorkMode.OneShot,
                    eventEnabled: true,
                    autoUpdate: false);
                operationTimer.LimitReached += CompleteOperation;
                Reset();
            }

            public void Reset()
            {
                lock(locker)
                {
                    resetAsserted = false;
                    ResetRegistersLocked(true);
                }
            }

            public uint Read(long offset)
            {
                lock(locker)
                {
                    if(!BusAccessibleLocked())
                    {
                        clockGatedAccessCount++;
                        return 0;
                    }
                    if(offset >= ContextBaseOffset
                        && offset < ContextBaseOffset + ContextRegisterCount * 4)
                    {
                        contextSwapUnsupportedUseCount++;
                        // RM0456 gives CSR0 reset value 2 (the vendor SVD says
                        // zero).  No live core context is fabricated.
                        return dinis && offset == ContextBaseOffset
                            ? Context0ResetValue : 0U;
                    }
                    if(offset >= DigestBaseOffset
                        && offset < DigestBaseOffset + DigestRegisterCount * 4)
                    {
                        return ReadDigestLocked(
                            (int)((offset - DigestBaseOffset) / 4));
                    }
                    if(offset >= DigestAliasBaseOffset
                        && offset < DigestAliasBaseOffset
                            + DigestAliasRegisterCount * 4)
                    {
                        return ReadDigestLocked(
                            (int)((offset - DigestAliasBaseOffset) / 4));
                    }
                    switch(offset)
                    {
                    case ControlOffset:
                        return ControlValueLocked();
                    case DataInputOffset:
                        return 0;
                    case StartOffset:
                        return start & ValidBitsMask;
                    case InterruptMaskOffset:
                        return interruptMask;
                    case StatusOffset:
                        return StatusValueLocked();
                    default:
                        unsupportedAccessCount++;
                        return 0;
                    }
                }
            }

            public void Write(long offset, uint value)
            {
                lock(locker)
                {
                    if(!BusAccessibleLocked())
                    {
                        clockGatedAccessCount++;
                        return;
                    }
                    if(offset >= ContextBaseOffset
                        && offset < ContextBaseOffset + ContextRegisterCount * 4)
                    {
                        // Context words are intentionally not accepted: doing
                        // so without restoring the compression state would be
                        // a false success.
                        contextSwapUnsupportedUseCount++;
                        return;
                    }
                    if((offset >= DigestBaseOffset
                            && offset < DigestBaseOffset
                                + DigestRegisterCount * 4)
                        || (offset >= DigestAliasBaseOffset
                            && offset < DigestAliasBaseOffset
                                + DigestAliasRegisterCount * 4))
                    {
                        return;
                    }
                    switch(offset)
                    {
                    case ControlOffset:
                        WriteControlLocked(value);
                        break;
                    case DataInputOffset:
                        WriteDataLocked(value);
                        break;
                    case StartOffset:
                        WriteStartLocked(value);
                        break;
                    case InterruptMaskOffset:
                        interruptMask = value & InterruptMask;
                        break;
                    case StatusOffset:
                        // DINIS/DCIS are rc_w0.  All other fields are
                        // hardware-owned and ignore writes.
                        if((value & DataInputInterruptStatus) == 0)
                        {
                            dinis = false;
                        }
                        if((value & DigestCompleteInterruptStatus) == 0)
                        {
                            dcis = false;
                        }
                        break;
                    default:
                        unsupportedAccessCount++;
                        break;
                    }
                    UpdateOutputsLocked();
                }
            }

            public void SetClockEnabled(bool enabled)
            {
                lock(locker)
                {
                    if(clockEnabled == enabled)
                    {
                        return;
                    }
                    clockEnabled = enabled;
                    if(busy)
                    {
                        // LimitTimer preserves its current cycle value while
                        // disabled, matching a stopped peripheral clock.
                        operationTimer.Enabled = enabled && !resetAsserted;
                    }
                    UpdateOutputsLocked();
                }
            }

            public void SetReset(bool asserted)
            {
                lock(locker)
                {
                    if(resetAsserted == asserted)
                    {
                        return;
                    }
                    resetAsserted = asserted;
                    if(asserted)
                    {
                        ResetRegistersLocked(false);
                    }
                    UpdateOutputsLocked();
                }
            }

            public void SetHClockFrequency(ulong frequency)
            {
                if(frequency == 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(frequency));
                }
                lock(locker)
                {
                    hclkFrequency = frequency;
                    operationTimer.Frequency = frequency;
                }
            }

            public void CountUnsupportedAccess()
            {
                lock(locker)
                {
                    unsupportedAccessCount++;
                }
            }

            public bool ClockEnabled
            {
                get { lock(locker) { return clockEnabled; } }
            }
            public bool ResetAsserted
            {
                get { lock(locker) { return resetAsserted; } }
            }
            public ulong HClockFrequency
            {
                get { lock(locker) { return hclkFrequency; } }
            }
            public uint PendingWordCount
            {
                get { lock(locker) { return (uint)Math.Min(31, fifoWordCount); } }
            }
            public ulong ScheduledHClockCycles
            {
                get { lock(locker) { return scheduledHClockCycles; } }
            }
            public ulong TotalScheduledHClockCycles
            {
                get { lock(locker) { return totalScheduledHClockCycles; } }
            }
            public ulong CompletedIntermediateBlockCount
            {
                get { lock(locker) { return completedIntermediateBlockCount; } }
            }
            public ulong CompletedDigestCount
            {
                get { lock(locker) { return completedDigestCount; } }
            }
            public ulong HmacUnsupportedUseCount
            {
                get { lock(locker) { return hmacUnsupportedUseCount; } }
            }
            public ulong DmaUnsupportedUseCount
            {
                get { lock(locker) { return dmaUnsupportedUseCount; } }
            }
            public ulong ContextSwapUnsupportedUseCount
            {
                get { lock(locker) { return contextSwapUnsupportedUseCount; } }
            }
            public ulong BusyWriteStallApproximationCount
            {
                get { lock(locker) { return busyWriteStallApproximationCount; } }
            }
            public ulong ClockGatedAccessCount
            {
                get { lock(locker) { return clockGatedAccessCount; } }
            }
            public ulong UnsupportedAccessCount
            {
                get { lock(locker) { return unsupportedAccessCount; } }
            }
            public ulong NonByteMessageCount
            {
                get { lock(locker) { return nonByteMessageCount; } }
            }

            public GPIO IRQ { get; }
            public GPIO DMARequest { get; }

            private void ResetRegistersLocked(bool clearDiagnostics)
            {
                StopTimerLocked();
                control = 0;
                activeControl = 0;
                start = 0;
                interruptMask = 0;
                dinis = true;
                dcis = false;
                dinNotEmpty = false;
                busy = false;
                finalRequested = false;
                coreInitialized = false;
                operationKind = OperationKind.None;
                fifoWordCount = 0;
                startedIntermediateBlockCount = 0;
                completedIntermediateBlockCount = 0;
                inputBytes.Clear();
                Array.Clear(digest, 0, digest.Length);
                scheduledHClockCycles = 0;
                totalScheduledHClockCycles = 0;
                if(clearDiagnostics)
                {
                    completedDigestCount = 0;
                    hmacUnsupportedUseCount = 0;
                    dmaUnsupportedUseCount = 0;
                    contextSwapUnsupportedUseCount = 0;
                    busyWriteStallApproximationCount = 0;
                    clockGatedAccessCount = 0;
                    unsupportedAccessCount = 0;
                    nonByteMessageCount = 0;
                }
                UpdateOutputsLocked();
            }

            private uint ControlValueLocked()
            {
                var value = control & ControlStoredMask;
                value |= ((uint)Math.Min(15, fifoWordCount) << 8)
                    & ControlWordsPushedMask;
                if(dinNotEmpty)
                {
                    value |= ControlDataNotEmpty;
                }
                return value;
            }

            private uint StatusValueLocked()
            {
                var value = 0U;
                if(dinis)
                {
                    value |= DataInputInterruptStatus;
                }
                if(dcis)
                {
                    value |= DigestCompleteInterruptStatus;
                }
                if((control & ControlDmaEnable) != 0)
                {
                    value |= DmaStatus;
                }
                if(busy)
                {
                    value |= BusyStatus;
                }
                value |= ((uint)Math.Min(31, fifoWordCount) << 9)
                    & StatusWordsPushedMask;
                if(dinNotEmpty)
                {
                    value |= StatusDataNotEmpty;
                }
                if(coreInitialized)
                {
                    var expected = busy ? 0 : Math.Max(0, 17 - fifoWordCount);
                    value |= ((uint)Math.Min(31, expected) << 16)
                        & StatusWordsExpectedMask;
                }
                return value;
            }

            private void WriteControlLocked(uint value)
            {
                var oldDmaEnabled = (control & ControlDmaEnable) != 0;
                control = value & ControlStoredMask;
                var dmaEnabled = (control & ControlDmaEnable) != 0;
                if(dmaEnabled && !oldDmaEnabled)
                {
                    // Request level is modeled, but no DMA acknowledge/burst
                    // payload protocol is claimed.
                    dmaUnsupportedUseCount++;
                }
                if((value & ControlInitialize) != 0)
                {
                    InitializeLocked();
                }
            }

            private void InitializeLocked()
            {
                StopTimerLocked();
                activeControl = control;
                start = 0;
                dinis = true;
                dcis = false;
                dinNotEmpty = false;
                busy = false;
                finalRequested = false;
                operationKind = OperationKind.None;
                coreInitialized = true;
                fifoWordCount = 0;
                startedIntermediateBlockCount = 0;
                completedIntermediateBlockCount = 0;
                inputBytes.Clear();
                Array.Clear(digest, 0, digest.Length);
                scheduledHClockCycles = 0;
                if((activeControl & ControlHmacMode) != 0)
                {
                    hmacUnsupportedUseCount++;
                }
            }

            private void WriteDataLocked(uint value)
            {
                if(finalRequested)
                {
                    unsupportedAccessCount++;
                    return;
                }
                if(fifoWordCount >= InputBufferWords)
                {
                    // A real AHB master stalls here. Renode's register API has
                    // no bus-wait return path, so retain the word for digest
                    // correctness and count the timing approximation.
                    busyWriteStallApproximationCount++;
                }
                AppendTransformedWordLocked(value);
                fifoWordCount++;
                dinNotEmpty = true;
                dinis = false;
                dcis = false;
                if(!busy && fifoWordCount >= CpuPartialTriggerWords)
                {
                    StartIntermediateLocked();
                }
            }

            private void WriteStartLocked(uint value)
            {
                if((value & StartDigestCalculation) == 0)
                {
                    start = value & ValidBitsMask;
                    return;
                }

                // RM0456: NBLW cannot be changed in the same access that sets
                // DCAL, so preserve the previous NBLW value.
                if(finalRequested)
                {
                    unsupportedAccessCount++;
                    return;
                }
                finalRequested = true;
                dinNotEmpty = false;
                dcis = false;
                if((activeControl & ControlHmacMode) != 0)
                {
                    // Most importantly, do not return a normal hash digest as
                    // if the three-stage HMAC sequence had succeeded.
                    return;
                }
                if(!busy)
                {
                    if(fifoWordCount >= CpuPartialTriggerWords)
                    {
                        StartIntermediateLocked();
                    }
                    else
                    {
                        StartFinalLocked();
                    }
                }
            }

            private void AppendTransformedWordLocked(uint value)
            {
                uint transformed;
                // Unlike ALGO/MODE/LKEY, RM0456 does not latch DATATYPE on
                // INIT; the format selected before each DIN write applies to
                // that word.
                switch((control & ControlDataTypeMask) >> 4)
                {
                case 0:
                    transformed = value;
                    break;
                case 1:
                    transformed = (value << 16) | (value >> 16);
                    break;
                case 2:
                    transformed = ((value & 0x000000FFU) << 24)
                        | ((value & 0x0000FF00U) << 8)
                        | ((value & 0x00FF0000U) >> 8)
                        | ((value & 0xFF000000U) >> 24);
                    break;
                default:
                    transformed = ReverseBits(value);
                    break;
                }
                inputBytes.Add((byte)(transformed >> 24));
                inputBytes.Add((byte)(transformed >> 16));
                inputBytes.Add((byte)(transformed >> 8));
                inputBytes.Add((byte)transformed);
            }

            private void StartIntermediateLocked()
            {
                if(busy || fifoWordCount < CpuPartialTriggerWords)
                {
                    return;
                }
                fifoWordCount -= CompressionBlockWords;
                startedIntermediateBlockCount++;
                ScheduleLocked(OperationKind.Intermediate,
                    CyclesPerBlockLocked());
            }

            private void StartFinalLocked()
            {
                if(busy)
                {
                    return;
                }
                var validBits = (int)(start & ValidBitsMask);
                ulong messageBitLength;
                if(inputBytes.Count == 0)
                {
                    messageBitLength = 0;
                    if(validBits != 0)
                    {
                        unsupportedAccessCount++;
                    }
                }
                else
                {
                    var lastWordBits = validBits == 0 ? 32 : validBits;
                    messageBitLength = (ulong)(inputBytes.Count - 4) * 8UL
                        + (ulong)lastWordBits;
                    if((lastWordBits & 7) != 0)
                    {
                        nonByteMessageCount++;
                    }
                }

                pendingMessageBitLength = messageBitLength;
                var paddedBlocks = (messageBitLength + 1UL + 64UL + 511UL)
                    / 512UL;
                var remainingBlocks = paddedBlocks
                    > completedIntermediateBlockCount
                    ? paddedBlocks - completedIntermediateBlockCount : 1UL;
                var cycles = remainingBlocks * CyclesPerBlockLocked();
                ScheduleLocked(OperationKind.Final, Math.Max(1UL, cycles));
            }

            private void ScheduleLocked(OperationKind kind, ulong cycles)
            {
                StopTimerLocked();
                operationKind = kind;
                busy = true;
                scheduledHClockCycles = cycles;
                totalScheduledHClockCycles += cycles;
                operationTimer.Frequency = hclkFrequency;
                operationTimer.Limit = cycles;
                operationTimer.ResetValue();
                operationTimer.Enabled = clockEnabled && !resetAsserted;
                UpdateOutputsLocked();
            }

            private void CompleteOperation()
            {
                lock(locker)
                {
                    operationTimer.Enabled = false;
                    operationTimer.ClearInterrupt();
                    if(resetAsserted)
                    {
                        return;
                    }
                    var completedKind = operationKind;
                    operationKind = OperationKind.None;
                    busy = false;
                    if(completedKind == OperationKind.Intermediate)
                    {
                        completedIntermediateBlockCount++;
                        if(fifoWordCount >= CpuPartialTriggerWords)
                        {
                            StartIntermediateLocked();
                            return;
                        }
                        if(finalRequested)
                        {
                            StartFinalLocked();
                            return;
                        }
                        dinis = fifoWordCount <= 1;
                    }
                    else if(completedKind == OperationKind.Final)
                    {
                        var result = BitHash.Compute(ActiveAlgorithmLocked(),
                            inputBytes.ToArray(), pendingMessageBitLength);
                        Array.Clear(digest, 0, digest.Length);
                        Array.Copy(result, digest, result.Length);
                        fifoWordCount = 0;
                        dcis = true;
                        dinis = true;
                        finalRequested = false;
                        completedDigestCount++;
                    }
                    UpdateOutputsLocked();
                }
            }

            private uint ReadDigestLocked(int index)
            {
                if(!dcis || busy || index < 0 || index >= DigestRegisterCount)
                {
                    return 0;
                }
                var validBytes = DigestByteCount(ActiveAlgorithmLocked());
                var byteIndex = index * 4;
                if(byteIndex >= validBytes)
                {
                    return 0;
                }
                return ((uint)digest[byteIndex] << 24)
                    | ((uint)digest[byteIndex + 1] << 16)
                    | ((uint)digest[byteIndex + 2] << 8)
                    | digest[byteIndex + 3];
            }

            private AlgorithmKind ActiveAlgorithmLocked()
            {
                var code = 0;
                if((activeControl & ControlAlgorithmLow) != 0)
                {
                    code |= 1;
                }
                if((activeControl & ControlAlgorithmHigh) != 0)
                {
                    code |= 2;
                }
                return (AlgorithmKind)code;
            }

            private ulong CyclesPerBlockLocked()
            {
                return ActiveAlgorithmLocked() == AlgorithmKind.SHA1
                    ? Sha1CyclesPerBlock : OtherCyclesPerBlock;
            }

            private void UpdateOutputsLocked()
            {
                if(!clockEnabled || resetAsserted)
                {
                    IRQ.Set(false);
                    DMARequest.Set(false);
                    return;
                }
                IRQ.Set(((interruptMask & InterruptDataInput) != 0 && dinis)
                    || ((interruptMask & InterruptDigestComplete) != 0
                        && dcis));
                DMARequest.Set((control & ControlDmaEnable) != 0
                    && dinis && !busy);
            }

            private bool BusAccessibleLocked()
            {
                return clockEnabled && !resetAsserted;
            }

            private void StopTimerLocked()
            {
                operationTimer.Enabled = false;
                operationTimer.ClearInterrupt();
            }

            private static uint ReverseBits(uint value)
            {
                value = ((value & 0x55555555U) << 1)
                    | ((value >> 1) & 0x55555555U);
                value = ((value & 0x33333333U) << 2)
                    | ((value >> 2) & 0x33333333U);
                value = ((value & 0x0F0F0F0FU) << 4)
                    | ((value >> 4) & 0x0F0F0F0FU);
                value = ((value & 0x00FF00FFU) << 8)
                    | ((value >> 8) & 0x00FF00FFU);
                return (value << 16) | (value >> 16);
            }

            private static int DigestByteCount(AlgorithmKind algorithm)
            {
                switch(algorithm)
                {
                case AlgorithmKind.MD5:
                    return 16;
                case AlgorithmKind.SHA1:
                    return 20;
                case AlgorithmKind.SHA224:
                    return 28;
                default:
                    return 32;
                }
            }

            private readonly object locker = new object();
            private readonly LimitTimer operationTimer;
            private readonly List<byte> inputBytes = new List<byte>();
            private readonly byte[] digest = new byte[32];

            private ulong hclkFrequency;
            private bool clockEnabled;
            private bool resetAsserted;
            private uint control;
            private uint activeControl;
            private uint start;
            private uint interruptMask;
            private bool dinis;
            private bool dcis;
            private bool dinNotEmpty;
            private bool busy;
            private bool finalRequested;
            private bool coreInitialized;
            private int fifoWordCount;
            private OperationKind operationKind;
            private ulong pendingMessageBitLength;
            private ulong startedIntermediateBlockCount;
            private ulong completedIntermediateBlockCount;
            private ulong completedDigestCount;
            private ulong scheduledHClockCycles;
            private ulong totalScheduledHClockCycles;
            private ulong hmacUnsupportedUseCount;
            private ulong dmaUnsupportedUseCount;
            private ulong contextSwapUnsupportedUseCount;
            private ulong busyWriteStallApproximationCount;
            private ulong clockGatedAccessCount;
            private ulong unsupportedAccessCount;
            private ulong nonByteMessageCount;

            private const long ControlOffset = 0x000;
            private const long DataInputOffset = 0x004;
            private const long StartOffset = 0x008;
            private const long DigestAliasBaseOffset = 0x00C;
            private const long InterruptMaskOffset = 0x020;
            private const long StatusOffset = 0x024;
            private const long ContextBaseOffset = 0x0F8;
            private const long DigestBaseOffset = 0x310;

            private const uint ControlInitialize = 1U << 2;
            private const uint ControlDmaEnable = 1U << 3;
            private const uint ControlDataTypeMask = 3U << 4;
            private const uint ControlHmacMode = 1U << 6;
            // STM32's HASH ALGO field is physically split: ALGO_0 is bit 7
            // and ALGO_1 is bit 18, despite a misleading contiguous Pos macro
            // in several CMSIS headers.
            private const uint ControlAlgorithmLow = 1U << 7;
            private const uint ControlWordsPushedMask = 0xFU << 8;
            private const uint ControlDataNotEmpty = 1U << 12;
            private const uint ControlMultipleDma = 1U << 13;
            private const uint ControlLongKey = 1U << 16;
            private const uint ControlAlgorithmHigh = 1U << 18;
            private const uint ControlStoredMask = ControlDmaEnable
                | ControlDataTypeMask | ControlHmacMode | ControlAlgorithmLow
                | ControlMultipleDma | ControlLongKey | ControlAlgorithmHigh;

            private const uint ValidBitsMask = 0x1FU;
            private const uint StartDigestCalculation = 1U << 8;
            private const uint InterruptDataInput = 1U << 0;
            private const uint InterruptDigestComplete = 1U << 1;
            private const uint InterruptMask = InterruptDataInput
                | InterruptDigestComplete;
            private const uint DataInputInterruptStatus = 1U << 0;
            private const uint DigestCompleteInterruptStatus = 1U << 1;
            private const uint DmaStatus = 1U << 2;
            private const uint BusyStatus = 1U << 3;
            private const uint StatusWordsPushedMask = 0x1FU << 9;
            private const uint StatusDataNotEmpty = 1U << 15;
            private const uint StatusWordsExpectedMask = 0x1FU << 16;

            private const int CompressionBlockWords = 16;
            private const int InputBufferWords = 17;
            private const int CpuPartialTriggerWords = 17;
            private const int ContextRegisterCount = 54;
            private const int DigestRegisterCount = 8;
            private const int DigestAliasRegisterCount = 5;
            private const uint Context0ResetValue = 2;
            private const ulong Sha1CyclesPerBlock = 82;
            private const ulong OtherCyclesPerBlock = 66;
        }

        private enum OperationKind
        {
            None,
            Intermediate,
            Final,
        }

        private enum AlgorithmKind
        {
            SHA1 = 0,
            MD5 = 1,
            SHA224 = 2,
            SHA256 = 3,
        }

        // Independent, bit-granular implementations are used because .NET's
        // standard hash API accepts bytes only, while HASH_STR.NBLW supports
        // every message bit length.
        private static class BitHash
        {
            public static byte[] Compute(AlgorithmKind algorithm,
                byte[] message, ulong bitLength)
            {
                if(bitLength > (ulong)message.Length * 8UL)
                {
                    throw new ArgumentOutOfRangeException(nameof(bitLength));
                }
                var padded = Pad(message, bitLength,
                    algorithm == AlgorithmKind.MD5);
                switch(algorithm)
                {
                case AlgorithmKind.MD5:
                    return ComputeMd5(padded);
                case AlgorithmKind.SHA1:
                    return ComputeSha1(padded);
                case AlgorithmKind.SHA224:
                    return ComputeSha2(padded, true);
                default:
                    return ComputeSha2(padded, false);
                }
            }

            private static byte[] Pad(byte[] message, ulong bitLength,
                bool littleEndianLength)
            {
                var totalBits = (bitLength + 1UL + 64UL + 511UL)
                    / 512UL * 512UL;
                if(totalBits / 8UL > Int32.MaxValue)
                {
                    throw new ArgumentOutOfRangeException(nameof(bitLength));
                }
                var result = new byte[(int)(totalBits / 8UL)];
                var usedBytes = (int)((bitLength + 7UL) / 8UL);
                if(usedBytes != 0)
                {
                    Array.Copy(message, result, usedBytes);
                }
                var partial = (int)(bitLength & 7UL);
                if(partial != 0)
                {
                    result[usedBytes - 1] &= (byte)(0xFF << (8 - partial));
                }
                var oneByte = (int)(bitLength / 8UL);
                var oneBit = (int)(bitLength & 7UL);
                result[oneByte] |= (byte)(1 << (7 - oneBit));

                for(var i = 0; i < 8; i++)
                {
                    var shift = littleEndianLength ? i * 8 : (7 - i) * 8;
                    result[result.Length - 8 + i] = (byte)(bitLength >> shift);
                }
                return result;
            }

            private static byte[] ComputeMd5(byte[] data)
            {
                var a0 = 0x67452301U;
                var b0 = 0xEFCDAB89U;
                var c0 = 0x98BADCFEU;
                var d0 = 0x10325476U;
                var words = new uint[16];
                for(var offset = 0; offset < data.Length; offset += 64)
                {
                    for(var i = 0; i < 16; i++)
                    {
                        var p = offset + i * 4;
                        words[i] = (uint)(data[p]
                            | data[p + 1] << 8
                            | data[p + 2] << 16
                            | data[p + 3] << 24);
                    }
                    var a = a0;
                    var b = b0;
                    var c = c0;
                    var d = d0;
                    for(var i = 0; i < 64; i++)
                    {
                        uint f;
                        int g;
                        if(i < 16)
                        {
                            f = (b & c) | (~b & d);
                            g = i;
                        }
                        else if(i < 32)
                        {
                            f = (d & b) | (~d & c);
                            g = (5 * i + 1) & 15;
                        }
                        else if(i < 48)
                        {
                            f = b ^ c ^ d;
                            g = (3 * i + 5) & 15;
                        }
                        else
                        {
                            f = c ^ (b | ~d);
                            g = (7 * i) & 15;
                        }
                        var oldD = d;
                        d = c;
                        c = b;
                        var sum = unchecked(a + f + Md5Constants[i]
                            + words[g]);
                        b = unchecked(b + RotateLeft(sum, Md5Shifts[i]));
                        a = oldD;
                    }
                    a0 = unchecked(a0 + a);
                    b0 = unchecked(b0 + b);
                    c0 = unchecked(c0 + c);
                    d0 = unchecked(d0 + d);
                }
                var result = new byte[16];
                WriteUInt32Little(result, 0, a0);
                WriteUInt32Little(result, 4, b0);
                WriteUInt32Little(result, 8, c0);
                WriteUInt32Little(result, 12, d0);
                return result;
            }

            private static byte[] ComputeSha1(byte[] data)
            {
                var h0 = 0x67452301U;
                var h1 = 0xEFCDAB89U;
                var h2 = 0x98BADCFEU;
                var h3 = 0x10325476U;
                var h4 = 0xC3D2E1F0U;
                var words = new uint[80];
                for(var offset = 0; offset < data.Length; offset += 64)
                {
                    for(var i = 0; i < 16; i++)
                    {
                        words[i] = ReadUInt32Big(data, offset + i * 4);
                    }
                    for(var i = 16; i < 80; i++)
                    {
                        words[i] = RotateLeft(words[i - 3] ^ words[i - 8]
                            ^ words[i - 14] ^ words[i - 16], 1);
                    }
                    var a = h0;
                    var b = h1;
                    var c = h2;
                    var d = h3;
                    var e = h4;
                    for(var i = 0; i < 80; i++)
                    {
                        uint f;
                        uint k;
                        if(i < 20)
                        {
                            f = (b & c) | (~b & d);
                            k = 0x5A827999U;
                        }
                        else if(i < 40)
                        {
                            f = b ^ c ^ d;
                            k = 0x6ED9EBA1U;
                        }
                        else if(i < 60)
                        {
                            f = (b & c) | (b & d) | (c & d);
                            k = 0x8F1BBCDCU;
                        }
                        else
                        {
                            f = b ^ c ^ d;
                            k = 0xCA62C1D6U;
                        }
                        var temporary = unchecked(RotateLeft(a, 5) + f + e
                            + k + words[i]);
                        e = d;
                        d = c;
                        c = RotateLeft(b, 30);
                        b = a;
                        a = temporary;
                    }
                    h0 = unchecked(h0 + a);
                    h1 = unchecked(h1 + b);
                    h2 = unchecked(h2 + c);
                    h3 = unchecked(h3 + d);
                    h4 = unchecked(h4 + e);
                }
                var result = new byte[20];
                WriteUInt32Big(result, 0, h0);
                WriteUInt32Big(result, 4, h1);
                WriteUInt32Big(result, 8, h2);
                WriteUInt32Big(result, 12, h3);
                WriteUInt32Big(result, 16, h4);
                return result;
            }

            private static byte[] ComputeSha2(byte[] data, bool sha224)
            {
                var hash = sha224
                    ? new uint[] { 0xC1059ED8U, 0x367CD507U, 0x3070DD17U,
                        0xF70E5939U, 0xFFC00B31U, 0x68581511U,
                        0x64F98FA7U, 0xBEFA4FA4U }
                    : new uint[] { 0x6A09E667U, 0xBB67AE85U, 0x3C6EF372U,
                        0xA54FF53AU, 0x510E527FU, 0x9B05688CU,
                        0x1F83D9ABU, 0x5BE0CD19U };
                var words = new uint[64];
                for(var offset = 0; offset < data.Length; offset += 64)
                {
                    for(var i = 0; i < 16; i++)
                    {
                        words[i] = ReadUInt32Big(data, offset + i * 4);
                    }
                    for(var i = 16; i < 64; i++)
                    {
                        var s0 = RotateRight(words[i - 15], 7)
                            ^ RotateRight(words[i - 15], 18)
                            ^ (words[i - 15] >> 3);
                        var s1 = RotateRight(words[i - 2], 17)
                            ^ RotateRight(words[i - 2], 19)
                            ^ (words[i - 2] >> 10);
                        words[i] = unchecked(words[i - 16] + s0
                            + words[i - 7] + s1);
                    }
                    var a = hash[0];
                    var b = hash[1];
                    var c = hash[2];
                    var d = hash[3];
                    var e = hash[4];
                    var f = hash[5];
                    var g = hash[6];
                    var h = hash[7];
                    for(var i = 0; i < 64; i++)
                    {
                        var big1 = RotateRight(e, 6) ^ RotateRight(e, 11)
                            ^ RotateRight(e, 25);
                        var choice = (e & f) ^ (~e & g);
                        var temporary1 = unchecked(h + big1 + choice
                            + Sha2Constants[i] + words[i]);
                        var big0 = RotateRight(a, 2) ^ RotateRight(a, 13)
                            ^ RotateRight(a, 22);
                        var majority = (a & b) ^ (a & c) ^ (b & c);
                        var temporary2 = unchecked(big0 + majority);
                        h = g;
                        g = f;
                        f = e;
                        e = unchecked(d + temporary1);
                        d = c;
                        c = b;
                        b = a;
                        a = unchecked(temporary1 + temporary2);
                    }
                    hash[0] = unchecked(hash[0] + a);
                    hash[1] = unchecked(hash[1] + b);
                    hash[2] = unchecked(hash[2] + c);
                    hash[3] = unchecked(hash[3] + d);
                    hash[4] = unchecked(hash[4] + e);
                    hash[5] = unchecked(hash[5] + f);
                    hash[6] = unchecked(hash[6] + g);
                    hash[7] = unchecked(hash[7] + h);
                }
                var wordCount = sha224 ? 7 : 8;
                var result = new byte[wordCount * 4];
                for(var i = 0; i < wordCount; i++)
                {
                    WriteUInt32Big(result, i * 4, hash[i]);
                }
                return result;
            }

            private static uint ReadUInt32Big(byte[] data, int offset)
            {
                return ((uint)data[offset] << 24)
                    | ((uint)data[offset + 1] << 16)
                    | ((uint)data[offset + 2] << 8)
                    | data[offset + 3];
            }

            private static void WriteUInt32Big(byte[] data, int offset,
                uint value)
            {
                data[offset] = (byte)(value >> 24);
                data[offset + 1] = (byte)(value >> 16);
                data[offset + 2] = (byte)(value >> 8);
                data[offset + 3] = (byte)value;
            }

            private static void WriteUInt32Little(byte[] data, int offset,
                uint value)
            {
                data[offset] = (byte)value;
                data[offset + 1] = (byte)(value >> 8);
                data[offset + 2] = (byte)(value >> 16);
                data[offset + 3] = (byte)(value >> 24);
            }

            private static uint RotateLeft(uint value, int amount)
            {
                return (value << amount) | (value >> (32 - amount));
            }

            private static uint RotateRight(uint value, int amount)
            {
                return (value >> amount) | (value << (32 - amount));
            }

            private static readonly int[] Md5Shifts = new int[]
            {
                7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22,
                5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20,
                4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23,
                6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21,
            };

            private static readonly uint[] Md5Constants = new uint[]
            {
                0xD76AA478U, 0xE8C7B756U, 0x242070DBU, 0xC1BDCEEEU,
                0xF57C0FAFU, 0x4787C62AU, 0xA8304613U, 0xFD469501U,
                0x698098D8U, 0x8B44F7AFU, 0xFFFF5BB1U, 0x895CD7BEU,
                0x6B901122U, 0xFD987193U, 0xA679438EU, 0x49B40821U,
                0xF61E2562U, 0xC040B340U, 0x265E5A51U, 0xE9B6C7AAU,
                0xD62F105DU, 0x02441453U, 0xD8A1E681U, 0xE7D3FBC8U,
                0x21E1CDE6U, 0xC33707D6U, 0xF4D50D87U, 0x455A14EDU,
                0xA9E3E905U, 0xFCEFA3F8U, 0x676F02D9U, 0x8D2A4C8AU,
                0xFFFA3942U, 0x8771F681U, 0x6D9D6122U, 0xFDE5380CU,
                0xA4BEEA44U, 0x4BDECFA9U, 0xF6BB4B60U, 0xBEBFBC70U,
                0x289B7EC6U, 0xEAA127FAU, 0xD4EF3085U, 0x04881D05U,
                0xD9D4D039U, 0xE6DB99E5U, 0x1FA27CF8U, 0xC4AC5665U,
                0xF4292244U, 0x432AFF97U, 0xAB9423A7U, 0xFC93A039U,
                0x655B59C3U, 0x8F0CCC92U, 0xFFEFF47DU, 0x85845DD1U,
                0x6FA87E4FU, 0xFE2CE6E0U, 0xA3014314U, 0x4E0811A1U,
                0xF7537E82U, 0xBD3AF235U, 0x2AD7D2BBU, 0xEB86D391U,
            };

            private static readonly uint[] Sha2Constants = new uint[]
            {
                0x428A2F98U, 0x71374491U, 0xB5C0FBCFU, 0xE9B5DBA5U,
                0x3956C25BU, 0x59F111F1U, 0x923F82A4U, 0xAB1C5ED5U,
                0xD807AA98U, 0x12835B01U, 0x243185BEU, 0x550C7DC3U,
                0x72BE5D74U, 0x80DEB1FEU, 0x9BDC06A7U, 0xC19BF174U,
                0xE49B69C1U, 0xEFBE4786U, 0x0FC19DC6U, 0x240CA1CCU,
                0x2DE92C6FU, 0x4A7484AAU, 0x5CB0A9DCU, 0x76F988DAU,
                0x983E5152U, 0xA831C66DU, 0xB00327C8U, 0xBF597FC7U,
                0xC6E00BF3U, 0xD5A79147U, 0x06CA6351U, 0x14292967U,
                0x27B70A85U, 0x2E1B2138U, 0x4D2C6DFCU, 0x53380D13U,
                0x650A7354U, 0x766A0ABBU, 0x81C2C92EU, 0x92722C85U,
                0xA2BFE8A1U, 0xA81A664BU, 0xC24B8B70U, 0xC76C51A3U,
                0xD192E819U, 0xD6990624U, 0xF40E3585U, 0x106AA070U,
                0x19A4C116U, 0x1E376C08U, 0x2748774CU, 0x34B0BCB5U,
                0x391C0CB3U, 0x4ED8AA4AU, 0x5B9CCA4FU, 0x682E6FF3U,
                0x748F82EEU, 0x78A5636FU, 0x84C87814U, 0x8CC70208U,
                0x90BEFFFAU, 0xA4506CEBU, 0xBEF9A3F7U, 0xC67178F2U,
            };
        }

        private readonly HASHState state;
        private readonly bool secureAlias;

        private const int ClockEnableInput = 0;
        private const int ResetInput = 1;
        private const long RegisterWindowSize = 0x400;
    }
}
