// STM32U575 CORDIC coprocessor behavioral model.
//
// The programmer-visible contract follows RM0456 Rev 7 section 25:
// * one physical state may be registered at the secure and non-secure aliases;
// * CSR/WDATA/RDATA, retained ARG2, q1.31 and packed q1.15 transfers;
// * all ten documented functions and the one-operation pending pipeline;
// * RRDY, interrupt, DMA read/write request and clock/reset inputs;
// * PRECISION schedules exactly the documented number of virtual HCLK cycles.
//
// The numeric path is integer-only.  It uses a 24-bit quantized CORDIC engine,
// integer-generated micro-angles/gain factors, and no host transcendental or
// floating-point result path.  RM0456 does not specify the silicon's exact
// internal rounding points or AHB wait-state timing.  Uses of those boundaries
// are exposed by diagnostic counters and are never silently called exact.

using System;
using System.Numerics;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_CORDIC : IDoubleWordPeripheral, IKnownSize,
        IGPIOReceiver, ISTM32U5HClockConsumer
    {
        public STM32U5_CORDIC(IMachine machine,
            ulong hclkFrequency = 160000000,
            bool clockEnabled = false,
            STM32U5_CORDIC sharedCordic = null,
            ISTM32U5HClockProvider clockProvider = null)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            if(sharedCordic != null)
            {
                if(clockProvider != null)
                {
                    throw new ConstructionException(
                        "Only the physical STM32U5 CORDIC may register an RCC clock provider");
                }
                state = sharedCordic.state;
                return;
            }
            if(clockProvider != null)
            {
                hclkFrequency = clockProvider.GetHClockFrequency();
            }
            if(hclkFrequency == 0)
            {
                throw new ConstructionException(
                    "STM32U5 CORDIC HCLK frequency must be greater than zero");
            }
            state = new CORDICState(machine, this, hclkFrequency,
                clockEnabled);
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
                break;
            }
        }

        public void SetClockEnabled(bool enabled) =>
            state.SetClockEnabled(enabled);
        public void SetReset(bool asserted) => state.SetReset(asserted);
        public void SetHClockFrequency(ulong frequency) =>
            state.SetHClockFrequency(frequency);

        void ISTM32U5HClockConsumer.UpdateHClockFrequency(ulong frequency)
        {
            state.SetHClockFrequency(frequency);
        }

        public bool GetClockEnabled() => state.ClockEnabled;
        public bool GetResetAsserted() => state.ResetAsserted;
        public ulong GetHClockFrequency() => state.HClockFrequency;
        public ulong GetScheduledHClockCycles() =>
            state.ScheduledHClockCycles;
        public ulong GetTotalScheduledHClockCycles() =>
            state.TotalScheduledHClockCycles;
        public ulong GetCompletedOperationCount() =>
            state.CompletedOperationCount;
        public uint GetArgumentWritesReceived() =>
            state.ArgumentWritesReceived;
        public bool GetOperationBusy() => state.OperationBusy;
        public bool GetOperationPending() => state.OperationPending;

        public ulong GetReservedConfigurationUseCount() =>
            state.ReservedConfigurationUseCount;
        public ulong GetInvalidScaleUseCount() =>
            state.InvalidScaleUseCount;
        public ulong GetInvalidWidthConfigurationCount() =>
            state.InvalidWidthConfigurationCount;
        public ulong GetOutOfRangeInputCount() =>
            state.OutOfRangeInputCount;
        public ulong GetOutputSaturationCount() =>
            state.OutputSaturationCount;
        public ulong GetRoundingApproximationCount() =>
            state.RoundingApproximationCount;
        public ulong GetPipelineTimingApproximationCount() =>
            state.PipelineTimingApproximationCount;
        public ulong GetBlockingReadApproximationCount() =>
            state.BlockingReadApproximationCount;
        public ulong GetPendingOverwriteCount() =>
            state.PendingOverwriteCount;
        public ulong GetClockGatedAccessCount() =>
            state.ClockGatedAccessCount;
        public ulong GetReservedBitWriteCount() =>
            state.ReservedBitWriteCount;
        public ulong GetUnsupportedAccessCount() =>
            state.UnsupportedAccessCount;

        public bool SupportsAllDocumentedFunctions() => true;
        public bool SupportsQ31AndPackedQ15() => true;
        public bool SupportsZeroOverheadPipeline() => true;
        public bool SupportsDMAHandshake() => true;
        public bool UsesIntegerFixedPoint() => true;
        public bool UsesVirtualTime() => true;
        public bool IsDocumentedProcessingCycleAccurate() => true;
        public bool IsCycleAccurate() => false;
        public string GetFidelityStatus() =>
            "all documented CORDIC functions and processing cycles; "
            + "integer 24-bit engine; silicon rounding points and blocking "
            + "AHB wait-state timing remain explicit approximations";
        public string GetProcessingTimingModel() =>
            "virtual HCLK: PRECISION=1..15 schedules exactly that many "
            + "cycles (four CORDIC iterations per cycle); clock gating pauses";

        // Exact STM32U575 production wiring evidence (CMSIS/HAL/SVD).
        public uint GetProductionRccEnableMask() => 1U << 1;
        public uint GetProductionRccResetMask() => 1U << 1;
        public uint GetProductionIrqNumber() => 123U;
        public uint GetProductionDmaReadRequest() => 101U;
        public uint GetProductionDmaWriteRequest() => 102U;

        public GPIO IRQ => state.IRQ;
        public GPIO DMAReadRequest => state.DMAReadRequest;
        public GPIO DMAWriteRequest => state.DMAWriteRequest;
        public long Size => RegisterWindowSize;

        private sealed class CORDICState
        {
            public CORDICState(IMachine machine, IPeripheral owner,
                ulong hclkFrequency, bool clockEnabled)
            {
                this.hclkFrequency = hclkFrequency;
                this.clockEnabled = clockEnabled;
                IRQ = new GPIO();
                DMAReadRequest = new GPIO();
                DMAWriteRequest = new GPIO();
                operationTimer = new LimitTimer(machine.ClockSource,
                    frequency: hclkFrequency,
                    owner: owner,
                    localName: "stm32u5CordicOperation",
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
                    switch(offset)
                    {
                    case ControlStatusOffset:
                        return controlStatus | (resultReady
                            ? ResultReadyMask : 0U);
                    case ArgumentOffset:
                        // CORDIC_WDATA is write-only.
                        unsupportedAccessCount++;
                        return 0;
                    case ResultOffset:
                        return ReadResultLocked();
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
                    switch(offset)
                    {
                    case ControlStatusOffset:
                        WriteControlStatusLocked(value);
                        break;
                    case ArgumentOffset:
                        WriteArgumentLocked(value);
                        break;
                    case ResultOffset:
                        // CORDIC_RDATA is read-only.
                        unsupportedAccessCount++;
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
                    if(operationBusy)
                    {
                        // LimitTimer retains its current cycle value while
                        // disabled, matching a stopped peripheral HCLK.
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
            public ulong ScheduledHClockCycles
            {
                get { lock(locker) { return scheduledHClockCycles; } }
            }
            public ulong TotalScheduledHClockCycles
            {
                get { lock(locker) { return totalScheduledHClockCycles; } }
            }
            public ulong CompletedOperationCount
            {
                get { lock(locker) { return completedOperationCount; } }
            }
            public uint ArgumentWritesReceived
            {
                get { lock(locker) { return (uint)argumentWritesReceived; } }
            }
            public bool OperationBusy
            {
                get { lock(locker) { return operationBusy; } }
            }
            public bool OperationPending
            {
                get { lock(locker) { return pendingOperation != null; } }
            }
            public ulong ReservedConfigurationUseCount
            {
                get { lock(locker) { return reservedConfigurationUseCount; } }
            }
            public ulong InvalidScaleUseCount
            {
                get { lock(locker) { return invalidScaleUseCount; } }
            }
            public ulong InvalidWidthConfigurationCount
            {
                get { lock(locker) { return invalidWidthConfigurationCount; } }
            }
            public ulong OutOfRangeInputCount
            {
                get { lock(locker) { return outOfRangeInputCount; } }
            }
            public ulong OutputSaturationCount
            {
                get { lock(locker) { return outputSaturationCount; } }
            }
            public ulong RoundingApproximationCount
            {
                get { lock(locker) { return roundingApproximationCount; } }
            }
            public ulong PipelineTimingApproximationCount
            {
                get { lock(locker) { return pipelineTimingApproximationCount; } }
            }
            public ulong BlockingReadApproximationCount
            {
                get { lock(locker) { return blockingReadApproximationCount; } }
            }
            public ulong PendingOverwriteCount
            {
                get { lock(locker) { return pendingOverwriteCount; } }
            }
            public ulong ClockGatedAccessCount
            {
                get { lock(locker) { return clockGatedAccessCount; } }
            }
            public ulong ReservedBitWriteCount
            {
                get { lock(locker) { return reservedBitWriteCount; } }
            }
            public ulong UnsupportedAccessCount
            {
                get { lock(locker) { return unsupportedAccessCount; } }
            }

            public GPIO IRQ { get; }
            public GPIO DMAReadRequest { get; }
            public GPIO DMAWriteRequest { get; }

            private void ResetRegistersLocked(bool clearDiagnostics)
            {
                StopTimerLocked();
                controlStatus = ControlStatusResetValue;
                retainedArgument2 = IntegerCORDIC.DefaultModulus;
                stagedConfiguration = 0;
                stagedArgument1 = BigInteger.Zero;
                stagedArgument2 = BigInteger.Zero;
                argumentWritesReceived = 0;
                activeOperation = null;
                pendingOperation = null;
                operationBusy = false;
                resultReady = false;
                resultReadIndex = 0;
                resultConfiguration = 0;
                encodedResult1 = 0;
                encodedResult2 = 0;
                scheduledHClockCycles = 0;
                if(clearDiagnostics)
                {
                    totalScheduledHClockCycles = 0;
                    completedOperationCount = 0;
                    reservedConfigurationUseCount = 0;
                    invalidScaleUseCount = 0;
                    invalidWidthConfigurationCount = 0;
                    outOfRangeInputCount = 0;
                    outputSaturationCount = 0;
                    roundingApproximationCount = 0;
                    pipelineTimingApproximationCount = 0;
                    blockingReadApproximationCount = 0;
                    pendingOverwriteCount = 0;
                    clockGatedAccessCount = 0;
                    reservedBitWriteCount = 0;
                    unsupportedAccessCount = 0;
                }
                UpdateOutputsLocked();
            }

            private void WriteControlStatusLocked(uint value)
            {
                if((value & ~(ControlStatusWritableMask
                    | ResultReadyMask)) != 0
                    || (value & ResultReadyMask) != 0)
                {
                    reservedBitWriteCount++;
                }
                var oldFunction = controlStatus & FunctionMask;
                controlStatus = value & ControlStatusWritableMask;
                if((controlStatus & FunctionMask) != oldFunction)
                {
                    // RM0456 guarantees ARG2 retention only while FUNC is
                    // unchanged.  A function change restores reset modulus.
                    retainedArgument2 = IntegerCORDIC.DefaultModulus;
                }
            }

            private void WriteArgumentLocked(uint value)
            {
                if(pendingOperation != null)
                {
                    // RM0456: any further WDATA access cancels and overwrites
                    // the single pending operation.
                    pendingOperation = null;
                    argumentWritesReceived = 0;
                    pendingOverwriteCount++;
                }

                if(argumentWritesReceived == 0)
                {
                    stagedConfiguration = controlStatus;
                    if((stagedConfiguration & ArgumentSizeMask) != 0)
                    {
                        stagedArgument1 = IntegerCORDIC.DecodeQ15(
                            (ushort)(value & 0xFFFFU));
                        stagedArgument2 = IntegerCORDIC.DecodeQ15(
                            (ushort)(value >> 16));
                        retainedArgument2 = stagedArgument2;
                    }
                    else
                    {
                        stagedArgument1 = IntegerCORDIC.DecodeQ31(value);
                        stagedArgument2 = retainedArgument2;
                    }
                    argumentWritesReceived = 1;
                    if((stagedConfiguration & NumberArgumentsMask) == 0)
                    {
                        CommitStagedOperationLocked();
                    }
                    return;
                }

                // A second write is meaningful for q1.31.  For the reserved
                // ARGSIZE=16/NARGS=1 combination it merely supplies the
                // required trigger; the already packed ARG1/ARG2 are kept.
                if((stagedConfiguration & ArgumentSizeMask) == 0)
                {
                    stagedArgument2 = IntegerCORDIC.DecodeQ31(value);
                    retainedArgument2 = stagedArgument2;
                }
                argumentWritesReceived = 2;
                CommitStagedOperationLocked();
            }

            private void CommitStagedOperationLocked()
            {
                var operation = new Operation(stagedConfiguration,
                    stagedArgument1, stagedArgument2);
                argumentWritesReceived = 0;
                pendingOperation = operation;
                if(activeOperation != null || operationBusy || resultReady)
                {
                    // The ordering is documented, but the exact AHB transfer
                    // boundary relative to the engine clock is not public.
                    pipelineTimingApproximationCount++;
                }
                StartPendingOperationLocked();
            }

            private void StartPendingOperationLocked()
            {
                if(pendingOperation == null || activeOperation != null
                    || operationBusy || resultReady || resetAsserted)
                {
                    return;
                }
                activeOperation = pendingOperation;
                pendingOperation = null;
                ValidateOperationLocked(activeOperation);

                var precision = (activeOperation.Configuration
                    & PrecisionMask) >> PrecisionShift;
                var cycles = precision == 0 ? 1UL : (ulong)precision;
                if(precision == 0)
                {
                    reservedConfigurationUseCount++;
                }
                operationBusy = true;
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
                    if(resetAsserted || activeOperation == null)
                    {
                        return;
                    }
                    var operation = activeOperation;
                    var values = IntegerCORDIC.Evaluate(operation);
                    activeOperation = null;
                    operationBusy = false;
                    resultConfiguration = operation.Configuration;
                    EncodeResultsLocked(values);
                    resultReadIndex = 0;
                    resultReady = true;
                    completedOperationCount++;
                    roundingApproximationCount++;
                    UpdateOutputsLocked();
                }
            }

            private uint ReadResultLocked()
            {
                if(!resultReady)
                {
                    // On silicon the AHB transaction stalls until a result is
                    // ready.  Renode's direct peripheral API cannot retain a
                    // monitor/bus transaction, so return zero and count it.
                    blockingReadApproximationCount++;
                    return 0;
                }

                uint result;
                var packed = (resultConfiguration & ResultSizeMask) != 0;
                var twoReads = (resultConfiguration & NumberResultsMask) != 0;
                if(packed)
                {
                    result = resultReadIndex == 0 ? encodedResult1 : 0U;
                }
                else
                {
                    result = resultReadIndex == 0
                        ? encodedResult1 : encodedResult2;
                }
                resultReadIndex++;
                if(!twoReads || resultReadIndex >= 2)
                {
                    resultReady = false;
                    resultReadIndex = 0;
                    StartPendingOperationLocked();
                }
                UpdateOutputsLocked();
                return result;
            }

            private void EncodeResultsLocked(ResultPair values)
            {
                bool saturated1;
                bool saturated2;
                if((resultConfiguration & ResultSizeMask) != 0)
                {
                    var low = IntegerCORDIC.EncodeQ15(values.First,
                        out saturated1);
                    var high = IntegerCORDIC.EncodeQ15(values.Second,
                        out saturated2);
                    encodedResult1 = (uint)low | ((uint)high << 16);
                    encodedResult2 = 0;
                }
                else
                {
                    encodedResult1 = IntegerCORDIC.EncodeQ31(values.First,
                        out saturated1);
                    encodedResult2 = IntegerCORDIC.EncodeQ31(values.Second,
                        out saturated2);
                }
                if(saturated1)
                {
                    outputSaturationCount++;
                }
                if(saturated2)
                {
                    outputSaturationCount++;
                }
            }

            private void ValidateOperationLocked(Operation operation)
            {
                var configuration = operation.Configuration;
                var function = configuration & FunctionMask;
                var scale = (configuration & ScaleMask) >> ScaleShift;
                if(function > SquareRootFunction)
                {
                    reservedConfigurationUseCount++;
                }
                if((configuration & ArgumentSizeMask) != 0
                    && (configuration & NumberArgumentsMask) != 0)
                {
                    invalidWidthConfigurationCount++;
                }
                if((configuration & ResultSizeMask) != 0
                    && (configuration & NumberResultsMask) != 0)
                {
                    invalidWidthConfigurationCount++;
                }

                var validScale = function == ArctangentFunction
                    || ((function == HyperbolicCosineFunction
                        || function == HyperbolicSineFunction
                        || function == HyperbolicArctangentFunction)
                        && scale == 1)
                    || (function == NaturalLogarithmFunction
                        && scale >= 1 && scale <= 4)
                    || (function == SquareRootFunction && scale <= 2)
                    || ((function == CosineFunction
                        || function == SineFunction
                        || function == PhaseFunction
                        || function == ModulusFunction) && scale == 0);
                if(!validScale)
                {
                    invalidScaleUseCount++;
                }

                if(!IntegerCORDIC.InputInDocumentedRange(operation))
                {
                    outOfRangeInputCount++;
                }
            }

            private void UpdateOutputsLocked()
            {
                var accessible = BusAccessibleLocked();
                IRQ.Set(accessible && resultReady
                    && (controlStatus & InterruptEnableMask) != 0);
                DMAReadRequest.Set(accessible && resultReady
                    && (controlStatus & DmaReadEnableMask) != 0);
                DMAWriteRequest.Set(accessible
                    && (controlStatus & DmaWriteEnableMask) != 0
                    && pendingOperation == null);
            }

            private bool BusAccessibleLocked()
            {
                return clockEnabled && !resetAsserted;
            }

            private void StopTimerLocked()
            {
                operationTimer.Enabled = false;
                operationTimer.ClearInterrupt();
                operationTimer.ResetValue();
            }

            private readonly object locker = new object();
            private readonly LimitTimer operationTimer;

            private ulong hclkFrequency;
            private bool clockEnabled;
            private bool resetAsserted;
            private uint controlStatus;
            private BigInteger retainedArgument2;
            private uint stagedConfiguration;
            private BigInteger stagedArgument1;
            private BigInteger stagedArgument2;
            private int argumentWritesReceived;
            private Operation activeOperation;
            private Operation pendingOperation;
            private bool operationBusy;
            private bool resultReady;
            private int resultReadIndex;
            private uint resultConfiguration;
            private uint encodedResult1;
            private uint encodedResult2;
            private ulong scheduledHClockCycles;
            private ulong totalScheduledHClockCycles;
            private ulong completedOperationCount;
            private ulong reservedConfigurationUseCount;
            private ulong invalidScaleUseCount;
            private ulong invalidWidthConfigurationCount;
            private ulong outOfRangeInputCount;
            private ulong outputSaturationCount;
            private ulong roundingApproximationCount;
            private ulong pipelineTimingApproximationCount;
            private ulong blockingReadApproximationCount;
            private ulong pendingOverwriteCount;
            private ulong clockGatedAccessCount;
            private ulong reservedBitWriteCount;
            private ulong unsupportedAccessCount;
        }

        private sealed class Operation
        {
            public Operation(uint configuration, BigInteger argument1,
                BigInteger argument2)
            {
                Configuration = configuration;
                Argument1 = argument1;
                Argument2 = argument2;
            }

            public uint Configuration { get; }
            public BigInteger Argument1 { get; }
            public BigInteger Argument2 { get; }
        }

        private struct ResultPair
        {
            public ResultPair(BigInteger first, BigInteger second)
            {
                First = first;
                Second = second;
            }

            public BigInteger First;
            public BigInteger Second;
        }

        private static class IntegerCORDIC
        {
            static IntegerCORDIC()
            {
                Unit = BigInteger.One << WorkingFractionBits;
                Half = Unit >> 1;
                Quarter = Unit >> 2;
                Pi = 16 * AtanSeries(Unit / 5)
                    - 4 * AtanSeries(Unit / 239);

                CircularAngles = new BigInteger[EngineIterations];
                CircularAngles[0] = Core(Unit >> 2);
                for(var index = 1; index < EngineIterations; index++)
                {
                    CircularAngles[index] = Core(
                        AtanSeries(Unit >> index) * Unit / Pi);
                }

                CircularCompensation = BuildCircularCompensation();
                HyperbolicSteps = BuildHyperbolicSteps();
                HyperbolicAngles = new BigInteger[EngineIterations];
                for(var index = 0; index < EngineIterations; index++)
                {
                    HyperbolicAngles[index] = Core(
                        AtanhSeries(Unit >> HyperbolicSteps[index]));
                }
                HyperbolicCompensation = BuildHyperbolicCompensation();
                DefaultModulus = DecodeQ31(0x7FFFFFFFU);
            }

            public static ResultPair Evaluate(Operation operation)
            {
                var configuration = operation.Configuration;
                var function = (int)(configuration & FunctionMask);
                var precision = (int)((configuration & PrecisionMask)
                    >> PrecisionShift);
                var iterations = precision == 0 ? IterationsPerCycle
                    : precision * IterationsPerCycle;
                if(iterations > EngineIterations)
                {
                    iterations = EngineIterations;
                }
                var scale = (int)((configuration & ScaleMask)
                    >> ScaleShift);

                switch(function)
                {
                case (int)CosineFunction:
                {
                    var values = CircularRotate(operation.Argument1,
                        operation.Argument2, iterations);
                    return values;
                }
                case (int)SineFunction:
                {
                    var values = CircularRotate(operation.Argument1,
                        operation.Argument2, iterations);
                    return new ResultPair(values.Second, values.First);
                }
                case (int)PhaseFunction:
                {
                    var values = CircularVector(operation.Argument1,
                        operation.Argument2, iterations);
                    return new ResultPair(values.Second, values.First);
                }
                case (int)ModulusFunction:
                    return CircularVector(operation.Argument1,
                        operation.Argument2, iterations);
                case (int)ArctangentFunction:
                {
                    var x = Unit >> scale;
                    var values = CircularVector(x, operation.Argument1,
                        iterations);
                    return new ResultPair(Core(values.Second >> scale),
                        BigInteger.Zero);
                }
                case (int)HyperbolicCosineFunction:
                {
                    var values = HyperbolicRotate(
                        Core(operation.Argument1 << scale), scale,
                        iterations);
                    return values;
                }
                case (int)HyperbolicSineFunction:
                {
                    var values = HyperbolicRotate(
                        Core(operation.Argument1 << scale), scale,
                        iterations);
                    return new ResultPair(values.Second, values.First);
                }
                case (int)HyperbolicArctangentFunction:
                {
                    var x = Unit >> scale;
                    var angle = HyperbolicVectorAngle(x,
                        operation.Argument1, iterations);
                    return new ResultPair(Core(angle >> scale),
                        BigInteger.Zero);
                }
                case (int)NaturalLogarithmFunction:
                {
                    var baseValue = Unit >> scale;
                    var x = Core((operation.Argument1 + baseValue) >> 1);
                    var y = Core((operation.Argument1 - baseValue) >> 1);
                    var angle = HyperbolicVectorAngle(x, y, iterations);
                    return new ResultPair(Core(angle >> scale),
                        BigInteger.Zero);
                }
                case (int)SquareRootFunction:
                {
                    var radicand = Core(operation.Argument1 >> scale);
                    return new ResultPair(HyperbolicSquareRoot(radicand,
                        iterations), BigInteger.Zero);
                }
                default:
                    return new ResultPair(BigInteger.Zero,
                        BigInteger.Zero);
                }
            }

            public static bool InputInDocumentedRange(Operation operation)
            {
                var function = operation.Configuration & FunctionMask;
                var scale = (int)((operation.Configuration & ScaleMask)
                    >> ScaleShift);
                var first = operation.Argument1;
                var second = operation.Argument2;
                if(function == CosineFunction || function == SineFunction)
                {
                    return second.Sign >= 0 && second <= Unit;
                }
                if(function == PhaseFunction || function == ModulusFunction)
                {
                    return Multiply(first, first) + Multiply(second, second)
                        <= Unit;
                }
                if(function == HyperbolicCosineFunction
                    || function == HyperbolicSineFunction)
                {
                    return Absolute(first) * 1000 <= Unit * 559;
                }
                if(function == HyperbolicArctangentFunction)
                {
                    return Absolute(first) * 1000 <= Unit * 403;
                }
                if(function == NaturalLogarithmFunction)
                {
                    if(first.Sign <= 0)
                    {
                        return false;
                    }
                    var original = first << scale;
                    return original * 1000 >= Unit * 107
                        && original * 100 <= Unit * 935;
                }
                if(function == SquareRootFunction)
                {
                    if(first.Sign < 0)
                    {
                        return false;
                    }
                    var original = first << scale;
                    return original * 1000 >= Unit * 27
                        && original * 100 <= Unit * 234;
                }
                return function <= ArctangentFunction;
            }

            public static BigInteger DecodeQ31(uint raw)
            {
                var signed = unchecked((int)raw);
                return Core(new BigInteger(signed)
                    << (WorkingFractionBits - 31));
            }

            public static BigInteger DecodeQ15(ushort raw)
            {
                var signed = unchecked((short)raw);
                return Core(new BigInteger(signed)
                    << (WorkingFractionBits - 15));
            }

            public static uint EncodeQ31(BigInteger value,
                out bool saturated)
            {
                var encoded = EncodeSigned(value, 31, out saturated);
                return unchecked((uint)(int)encoded);
            }

            public static ushort EncodeQ15(BigInteger value,
                out bool saturated)
            {
                var encoded = EncodeSigned(value, 15, out saturated);
                return unchecked((ushort)(short)encoded);
            }

            public static readonly BigInteger DefaultModulus;

            private static ResultPair CircularRotate(BigInteger angle,
                BigInteger modulus, int iterations)
            {
                var z = NormalizeCircularAngle(Core(angle));
                var x = Core(Multiply(CircularCompensation, modulus));
                var y = BigInteger.Zero;
                if(z > Half)
                {
                    x = -x;
                    z -= Unit;
                }
                else if(z < -Half)
                {
                    x = -x;
                    z += Unit;
                }

                for(var index = 0; index < iterations; index++)
                {
                    var oldX = x;
                    var oldY = y;
                    if(z.Sign >= 0)
                    {
                        x = Core(oldX - (oldY >> index));
                        y = Core(oldY + (oldX >> index));
                        z = Core(z - CircularAngles[index]);
                    }
                    else
                    {
                        x = Core(oldX + (oldY >> index));
                        y = Core(oldY - (oldX >> index));
                        z = Core(z + CircularAngles[index]);
                    }
                }
                return new ResultPair(x, y);
            }

            // Returns modulus in First and phase/pi in Second.
            private static ResultPair CircularVector(BigInteger inputX,
                BigInteger inputY, int iterations)
            {
                var x = Core(Multiply(inputX, CircularCompensation));
                var y = Core(Multiply(inputY, CircularCompensation));
                var z = BigInteger.Zero;
                if(x.Sign < 0)
                {
                    var originalYNonNegative = y.Sign >= 0;
                    x = -x;
                    y = -y;
                    z = originalYNonNegative ? Unit : -Unit;
                }
                for(var index = 0; index < iterations; index++)
                {
                    var oldX = x;
                    var oldY = y;
                    if(y.Sign >= 0)
                    {
                        x = Core(oldX + (oldY >> index));
                        y = Core(oldY - (oldX >> index));
                        z = Core(z + CircularAngles[index]);
                    }
                    else
                    {
                        x = Core(oldX - (oldY >> index));
                        y = Core(oldY + (oldX >> index));
                        z = Core(z - CircularAngles[index]);
                    }
                }
                return new ResultPair(x, NormalizeCircularAngle(z));
            }

            private static ResultPair HyperbolicRotate(BigInteger angle,
                int scale, int iterations)
            {
                var x = Core(Multiply(HyperbolicCompensation,
                    Unit >> scale));
                var y = BigInteger.Zero;
                var z = Core(angle);
                for(var index = 0; index < iterations; index++)
                {
                    var shift = HyperbolicSteps[index];
                    var oldX = x;
                    var oldY = y;
                    if(z.Sign >= 0)
                    {
                        x = Core(oldX + (oldY >> shift));
                        y = Core(oldY + (oldX >> shift));
                        z = Core(z - HyperbolicAngles[index]);
                    }
                    else
                    {
                        x = Core(oldX - (oldY >> shift));
                        y = Core(oldY - (oldX >> shift));
                        z = Core(z + HyperbolicAngles[index]);
                    }
                }
                return new ResultPair(x, y);
            }

            private static BigInteger HyperbolicVectorAngle(BigInteger inputX,
                BigInteger inputY, int iterations)
            {
                var x = Core(inputX);
                var y = Core(inputY);
                var z = BigInteger.Zero;
                for(var index = 0; index < iterations; index++)
                {
                    var shift = HyperbolicSteps[index];
                    var oldX = x;
                    var oldY = y;
                    if(y.Sign >= 0)
                    {
                        x = Core(oldX - (oldY >> shift));
                        y = Core(oldY - (oldX >> shift));
                        z = Core(z + HyperbolicAngles[index]);
                    }
                    else
                    {
                        x = Core(oldX + (oldY >> shift));
                        y = Core(oldY + (oldX >> shift));
                        z = Core(z - HyperbolicAngles[index]);
                    }
                }
                return z;
            }

            private static BigInteger HyperbolicSquareRoot(
                BigInteger radicand, int iterations)
            {
                if(radicand.Sign < 0)
                {
                    return BigInteger.Zero;
                }
                var x = Core(Multiply(radicand + Quarter,
                    HyperbolicCompensation));
                var y = Core(Multiply(radicand - Quarter,
                    HyperbolicCompensation));
                for(var index = 0; index < iterations; index++)
                {
                    var shift = HyperbolicSteps[index];
                    var oldX = x;
                    var oldY = y;
                    if(y.Sign >= 0)
                    {
                        x = Core(oldX - (oldY >> shift));
                        y = Core(oldY - (oldX >> shift));
                    }
                    else
                    {
                        x = Core(oldX + (oldY >> shift));
                        y = Core(oldY + (oldX >> shift));
                    }
                }
                return x;
            }

            private static BigInteger BuildCircularCompensation()
            {
                var gain = Unit;
                for(var index = 0; index < EngineIterations; index++)
                {
                    var squaredShift = index * 2;
                    var factor = SquareRootFixed(Unit
                        + (Unit >> squaredShift));
                    gain = Multiply(gain, factor);
                }
                return Core(Unit * Unit / gain);
            }

            private static int[] BuildHyperbolicSteps()
            {
                var result = new int[EngineIterations];
                var output = 0;
                for(var step = 1; output < EngineIterations; step++)
                {
                    result[output++] = step;
                    // A 24-bit engine repeats the fourth and thirteenth
                    // hyperbolic micro-rotations (the next repeat is 40).
                    if((step == 4 || step == 13)
                        && output < EngineIterations)
                    {
                        result[output++] = step;
                    }
                }
                return result;
            }

            private static BigInteger BuildHyperbolicCompensation()
            {
                var gain = Unit;
                for(var index = 0; index < EngineIterations; index++)
                {
                    var shift = HyperbolicSteps[index] * 2;
                    var factor = SquareRootFixed(Unit - (Unit >> shift));
                    gain = Multiply(gain, factor);
                }
                return Core(Unit * Unit / gain);
            }

            private static BigInteger AtanSeries(BigInteger value)
            {
                var squared = Multiply(value, value);
                var power = value;
                var sum = value;
                var subtract = true;
                for(var divisor = 3; divisor < 4096; divisor += 2)
                {
                    power = Multiply(power, squared);
                    var term = power / divisor;
                    if(term.IsZero)
                    {
                        break;
                    }
                    sum = subtract ? sum - term : sum + term;
                    subtract = !subtract;
                }
                return sum;
            }

            private static BigInteger AtanhSeries(BigInteger value)
            {
                var squared = Multiply(value, value);
                var power = value;
                var sum = value;
                for(var divisor = 3; divisor < 4096; divisor += 2)
                {
                    power = Multiply(power, squared);
                    var term = power / divisor;
                    if(term.IsZero)
                    {
                        break;
                    }
                    sum += term;
                }
                return sum;
            }

            private static BigInteger SquareRootFixed(BigInteger value)
            {
                if(value.Sign <= 0)
                {
                    return BigInteger.Zero;
                }
                return IntegerSquareRoot(value * Unit);
            }

            private static BigInteger IntegerSquareRoot(BigInteger value)
            {
                if(value.Sign <= 0)
                {
                    return BigInteger.Zero;
                }
                var estimate = BigInteger.One
                    << ((BitLength(value) + 1) / 2);
                while(true)
                {
                    var next = (estimate + value / estimate) >> 1;
                    if(next >= estimate)
                    {
                        return estimate;
                    }
                    estimate = next;
                }
            }

            private static int BitLength(BigInteger value)
            {
                var bytes = value.ToByteArray();
                var highest = bytes.Length - 1;
                while(highest > 0 && bytes[highest] == 0)
                {
                    highest--;
                }
                var result = highest * 8;
                var high = bytes[highest];
                while(high != 0)
                {
                    result++;
                    high >>= 1;
                }
                return result;
            }

            private static BigInteger Multiply(BigInteger left,
                BigInteger right)
            {
                return (left * right) >> WorkingFractionBits;
            }

            private static BigInteger Core(BigInteger value)
            {
                return (value >> CoreDiscardBits) << CoreDiscardBits;
            }

            private static BigInteger NormalizeCircularAngle(BigInteger value)
            {
                var fullTurn = Unit << 1;
                while(value >= Unit)
                {
                    value -= fullTurn;
                }
                while(value < -Unit)
                {
                    value += fullTurn;
                }
                return Core(value);
            }

            private static BigInteger Absolute(BigInteger value)
            {
                return value.Sign < 0 ? -value : value;
            }

            private static long EncodeSigned(BigInteger value,
                int fractionalBits, out bool saturated)
            {
                value = Core(value);
                var minimum = -Unit;
                var maximum = Unit - (Unit >> fractionalBits);
                saturated = false;
                if(value < minimum)
                {
                    value = minimum;
                    saturated = true;
                }
                else if(value > maximum)
                {
                    value = maximum;
                    saturated = true;
                }
                return (long)(value
                    >> (WorkingFractionBits - fractionalBits));
            }

            private static readonly BigInteger Unit;
            private static readonly BigInteger Half;
            private static readonly BigInteger Quarter;
            private static readonly BigInteger Pi;
            private static readonly BigInteger[] CircularAngles;
            private static readonly BigInteger CircularCompensation;
            private static readonly int[] HyperbolicSteps;
            private static readonly BigInteger[] HyperbolicAngles;
            private static readonly BigInteger HyperbolicCompensation;

            private const int WorkingFractionBits = 72;
            private const int CoreFractionBits = 23;
            private const int CoreDiscardBits = WorkingFractionBits
                - CoreFractionBits;
            private const int EngineIterations = 24;
            private const int IterationsPerCycle = 4;
        }

        private const long RegisterWindowSize = 0x400;
        private const long ControlStatusOffset = 0x0;
        private const long ArgumentOffset = 0x4;
        private const long ResultOffset = 0x8;

        private const int ClockEnableInput = 0;
        private const int ResetInput = 1;

        private const uint ControlStatusResetValue = 0x00000050U;
        private const uint ControlStatusWritableMask = 0x007F07FFU;
        private const uint ResultReadyMask = 1U << 31;
        private const uint ArgumentSizeMask = 1U << 22;
        private const uint ResultSizeMask = 1U << 21;
        private const uint NumberArgumentsMask = 1U << 20;
        private const uint NumberResultsMask = 1U << 19;
        private const uint DmaWriteEnableMask = 1U << 18;
        private const uint DmaReadEnableMask = 1U << 17;
        private const uint InterruptEnableMask = 1U << 16;
        private const uint ScaleMask = 0x7U << 8;
        private const int ScaleShift = 8;
        private const uint PrecisionMask = 0xFU << 4;
        private const int PrecisionShift = 4;
        private const uint FunctionMask = 0xFU;

        private const uint CosineFunction = 0U;
        private const uint SineFunction = 1U;
        private const uint PhaseFunction = 2U;
        private const uint ModulusFunction = 3U;
        private const uint ArctangentFunction = 4U;
        private const uint HyperbolicCosineFunction = 5U;
        private const uint HyperbolicSineFunction = 6U;
        private const uint HyperbolicArctangentFunction = 7U;
        private const uint NaturalLogarithmFunction = 8U;
        private const uint SquareRootFunction = 9U;

        private readonly CORDICState state;
    }
}
