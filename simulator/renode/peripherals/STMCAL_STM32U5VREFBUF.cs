// STM32U575 voltage-reference buffer behavioral-partial model.
//
// Sources:
//   * RM0456 Rev 7, chapter 36 and VREF buffer mode table;
//   * DS13737 Rev 10, table 115 (1.5/1.8/2.048/2.5 V and 200/350/500 us
//     maximum startup at 0.5/1.1/1.5 uF);
//   * ST STM32U5 VREFBUF training Rev 1.0 (automatic per-scale factory trim
//     load and package availability);
//   * stm32u575xx.h / STM32CubeU5 HAL register contracts.
//
// STM32U575RIT6Q is a 64-pin part. VREF+ is double-bonded to VDDA in LQFP64,
// so the internal buffer is unavailable and must remain disabled. The model
// preserves register writes for observability, but never fabricates VRR or an
// internal analog output for a package-forbidden mode. Larger-package fixtures
// can opt in and exercise virtual-time startup and hold behavior.
//
// Exact die trim values, capacitor/ESR, load, temperature, VDDA transients and
// analog settling waveforms are not public model inputs. They are explicit
// constructor parameters/boundaries; this model does not claim AMS or cycle
// accuracy.

using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_VREFBUF : IDoubleWordPeripheral, IKnownSize,
        IGPIOReceiver
    {
        public STM32U5_VREFBUF(IMachine machine,
            bool secureAlias = true,
            bool privilegedAccess = true,
            bool clockEnabled = false,
            bool vrefPinAvailable = true,
            uint vddaMillivolts = 3300,
            uint externalVrefMillivolts = 3300,
            ulong startupTimeMicroseconds = 350,
            uint factoryTrimScale0 = 0,
            uint factoryTrimScale1 = 0,
            uint factoryTrimScale2 = 0,
            uint factoryTrimScale3 = 0,
            STM32U5_VREFBUF sharedVrefbuf = null,
            STM32U5_GTZC_TZSC accessController = null,
            STM32U5_GTZC_TZIC violationController = null)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            this.secureAlias = secureAlias;
            this.privilegedAccess = privilegedAccess;
            sysbus = machine.GetSystemBus(this);

            if(sharedVrefbuf != null)
            {
                if(accessController != null || violationController != null)
                {
                    throw new ConstructionException(
                        "Only the physical STM32U575 VREFBUF frontend may own GTZC links");
                }
                state = sharedVrefbuf.state;
                return;
            }
            if(accessController != null && accessController.Instance != 2)
            {
                throw new ConstructionException(
                    "STM32U575 VREFBUF protection belongs to GTZC2");
            }
            if(violationController != null && violationController.Instance != 2)
            {
                throw new ConstructionException(
                    "STM32U575 VREFBUF illegal-access event belongs to GTZC2");
            }
            if(vddaMillivolts == 0 || startupTimeMicroseconds == 0)
            {
                throw new ConstructionException(
                    "STM32U575 VREFBUF VDDA and startup time must be non-zero");
            }
            var trims = new[]
            {
                ValidateTrim(factoryTrimScale0),
                ValidateTrim(factoryTrimScale1),
                ValidateTrim(factoryTrimScale2),
                ValidateTrim(factoryTrimScale3),
            };
            state = new PhysicalState(machine, this, clockEnabled,
                vrefPinAvailable, vddaMillivolts, externalVrefMillivolts,
                startupTimeMicroseconds, trims, accessController,
                violationController);
        }

        public uint ReadDoubleWord(long offset)
        {
            GetTransactionAttributes(out var secure, out var privileged);
            return state.Read(offset, secure, privileged);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            GetTransactionAttributes(out var secure, out var privileged);
            state.Write(offset, value, secure, privileged);
        }

        public void Reset() => state.Reset();

        // GPIO 0 is RCC_APB3ENR.VREFEN. GPIO 1 is available to standalone
        // fixtures; production peripheral reset is owned by ResetFabric.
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
        public void SetVddaMillivolts(uint millivolts) =>
            state.SetVddaMillivolts(millivolts);
        public void SetExternalVrefMillivolts(uint millivolts) =>
            state.SetExternalVrefMillivolts(millivolts);

        public bool GetClockEnabled() => state.ClockEnabled;
        public bool GetResetAsserted() => state.ResetAsserted;
        public bool GetVrefPinAvailable() => state.VrefPinAvailable;
        public bool GetReady() => state.Ready;
        public bool GetStartupPending() => state.StartupPending;
        public uint GetMode() => state.Mode;
        public uint GetSelectedScale() => state.SelectedScale;
        public uint GetNominalOutputMillivolts() =>
            state.NominalOutputMillivolts;
        public uint GetOutputMillivolts() => state.OutputMillivolts;
        public uint GetVddaMillivolts() => state.VddaMillivolts;
        public uint GetExternalVrefMillivolts() =>
            state.ExternalVrefMillivolts;
        public ulong GetStartupTimeMicroseconds() =>
            state.StartupTimeMicroseconds;
        public ulong GetAutomaticTrimLoadCount() =>
            state.AutomaticTrimLoadCount;
        public ulong GetStartupCount() => state.StartupCount;
        public ulong GetStartupCompletionCount() =>
            state.StartupCompletionCount;
        public ulong GetPackageModeViolationCount() =>
            state.PackageModeViolationCount;
        public ulong GetInsufficientVddaCount() =>
            state.InsufficientVddaCount;
        public ulong GetReservedScaleCount() => state.ReservedScaleCount;
        public ulong GetSecurityViolationCount() =>
            state.SecurityViolationCount;
        public ulong GetClockGatedAccessCount() =>
            state.ClockGatedAccessCount;
        public ulong GetUnsupportedAccessCount() =>
            state.UnsupportedAccessCount;
        public ulong GetAnalogApproximationCount() =>
            state.AnalogApproximationCount;

        public GPIO ReferenceReady => state.ReferenceReady;
        public bool UsesVirtualTime() => true;
        public bool IsCycleAccurate() => false;
        public bool IsAnalogAccurate() => false;
        public bool HasExactRit6qPackageConstraint() =>
            !state.VrefPinAvailable;
        public int Gtzc2EventInput() => VrefbufGtzc2EventInput;
        public long RccResetOffset() => 0x80;
        public uint RccResetMask() => 1U << 20;
        public long RccEnableOffset() => 0xA8;
        public uint RccEnableMask() => 1U << 20;
        public string GetFidelityStatus() =>
            "behavioral-partial: exact registers/modes/aliases/RCC/GTZC and "
            + "package constraint; factory trim and AMS/PVT settling are explicit inputs";
        public string GetTimingBoundary() =>
            "DS13737 gives load-dependent min/typ/max startup, not a per-die "
            + "waveform; deterministic startupTimeMicroseconds is a fixture parameter";
        public string GetPackageBoundary() =>
            "STM32U575RIT6Q is LQFP64: VREF+ is double-bonded to VDDA, so "
            + "internal VREFBUF drive is unavailable and must remain disabled";

        public long Size => RegisterWindowSize;

        private static uint ValidateTrim(uint value)
        {
            if(value > TrimMask)
            {
                throw new ConstructionException(
                    "STM32U575 VREFBUF factory trim must be a 6-bit value");
            }
            return value;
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

        private sealed class PhysicalState
        {
            public PhysicalState(IMachine machine, IPeripheral owner,
                bool clockEnabled, bool vrefPinAvailable,
                uint vddaMillivolts, uint externalVrefMillivolts,
                ulong startupTimeMicroseconds, uint[] factoryTrims,
                STM32U5_GTZC_TZSC accessController,
                STM32U5_GTZC_TZIC violationController)
            {
                ClockEnabled = clockEnabled;
                VrefPinAvailable = vrefPinAvailable;
                VddaMillivolts = vddaMillivolts;
                ExternalVrefMillivolts = externalVrefMillivolts;
                StartupTimeMicroseconds = startupTimeMicroseconds;
                this.factoryTrims = factoryTrims;
                this.accessController = accessController;
                this.violationController = violationController;
                ReferenceReady = new GPIO();
                startupTimer = new LimitTimer(machine.ClockSource,
                    frequency: 1000000,
                    owner: owner,
                    localName: "stm32u575VrefbufStartup",
                    limit: startupTimeMicroseconds,
                    direction: Direction.Ascending,
                    enabled: false,
                    workMode: WorkMode.OneShot,
                    eventEnabled: true,
                    autoUpdate: false);
                startupTimer.LimitReached += CompleteStartup;
                Reset();
            }

            public uint Read(long offset, bool secure, bool privileged)
            {
                lock(locker)
                {
                    if(!AuthorizeLocked(secure, privileged))
                    {
                        return 0;
                    }
                    if(!BusAccessibleLocked())
                    {
                        ClockGatedAccessCount++;
                        return 0;
                    }
                    switch(offset)
                    {
                    case ControlStatusOffset:
                        return control | (Ready ? ReadyMask : 0U);
                    case CalibrationOffset:
                        return trim;
                    default:
                        UnsupportedAccessCount++;
                        return 0;
                    }
                }
            }

            public void Write(long offset, uint value, bool secure,
                bool privileged)
            {
                lock(locker)
                {
                    if(!AuthorizeLocked(secure, privileged))
                    {
                        return;
                    }
                    if(!BusAccessibleLocked())
                    {
                        ClockGatedAccessCount++;
                        return;
                    }
                    switch(offset)
                    {
                    case ControlStatusOffset:
                        WriteControlLocked(value);
                        break;
                    case CalibrationOffset:
                        if((value & ~TrimMask) != 0)
                        {
                            UnsupportedAccessCount++;
                        }
                        trim = value & TrimMask;
                        break;
                    default:
                        UnsupportedAccessCount++;
                        break;
                    }
                }
            }

            public void Reset()
            {
                lock(locker)
                {
                    ResetAsserted = false;
                    ResetRegistersLocked();
                    ResetCountersLocked();
                }
            }

            public void SetClockEnabled(bool enabled)
            {
                lock(locker)
                {
                    ClockEnabled = enabled;
                }
            }

            public void SetReset(bool asserted)
            {
                lock(locker)
                {
                    if(ResetAsserted == asserted)
                    {
                        return;
                    }
                    ResetAsserted = asserted;
                    if(asserted)
                    {
                        ResetRegistersLocked();
                    }
                    else
                    {
                        ResetRegistersLocked();
                    }
                }
            }

            public void SetVddaMillivolts(uint millivolts)
            {
                if(millivolts == 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(millivolts));
                }
                lock(locker)
                {
                    VddaMillivolts = millivolts;
                    ReevaluateModeLocked(false);
                }
            }

            public void SetExternalVrefMillivolts(uint millivolts)
            {
                lock(locker)
                {
                    ExternalVrefMillivolts = millivolts;
                }
            }

            public void CountUnsupportedAccess()
            {
                lock(locker)
                {
                    UnsupportedAccessCount++;
                }
            }

            public bool ClockEnabled { get; private set; }
            public bool ResetAsserted { get; private set; }
            public bool VrefPinAvailable { get; private set; }
            public bool Ready { get; private set; }
            public bool StartupPending => startupTimer.Enabled;
            public uint Mode => control & ModeMask;
            public uint SelectedScale => (control & ScaleMask) >> ScaleShift;
            public uint NominalOutputMillivolts =>
                NominalMillivolts(SelectedScale);
            public uint OutputMillivolts
            {
                get
                {
                    lock(locker)
                    {
                        if(!VrefPinAvailable)
                        {
                            return VddaMillivolts;
                        }
                        if(Mode == ExternalMode)
                        {
                            return ExternalVrefMillivolts;
                        }
                        if(Mode == PullDownMode)
                        {
                            return 0;
                        }
                        return (Ready || Mode == HoldMode)
                            ? NominalOutputMillivolts : 0;
                    }
                }
            }
            public uint VddaMillivolts { get; private set; }
            public uint ExternalVrefMillivolts { get; private set; }
            public ulong StartupTimeMicroseconds { get; private set; }
            public ulong AutomaticTrimLoadCount { get; private set; }
            public ulong StartupCount { get; private set; }
            public ulong StartupCompletionCount { get; private set; }
            public ulong PackageModeViolationCount { get; private set; }
            public ulong InsufficientVddaCount { get; private set; }
            public ulong ReservedScaleCount { get; private set; }
            public ulong SecurityViolationCount { get; private set; }
            public ulong ClockGatedAccessCount { get; private set; }
            public ulong UnsupportedAccessCount { get; private set; }
            public ulong AnalogApproximationCount { get; private set; }
            public GPIO ReferenceReady { get; private set; }

            private void WriteControlLocked(uint value)
            {
                if((value & ~ControlWritableMask & ~ReadyMask) != 0)
                {
                    UnsupportedAccessCount++;
                }
                var oldScale = SelectedScale;
                var oldMode = Mode;
                control = value & ControlWritableMask;
                var scaleChanged = SelectedScale != oldScale;
                if(scaleChanged)
                {
                    LoadFactoryTrimLocked();
                }
                ReevaluateModeLocked(scaleChanged || Mode != oldMode);
            }

            private void ReevaluateModeLocked(bool configurationChanged)
            {
                if(!VrefPinAvailable)
                {
                    CancelStartupLocked();
                    SetReadyLocked(false);
                    if(Mode != ExternalMode && configurationChanged)
                    {
                        PackageModeViolationCount++;
                    }
                    return;
                }

                switch(Mode)
                {
                case InternalMode:
                    if(SelectedScale > 3)
                    {
                        ReservedScaleCount++;
                        CancelStartupLocked();
                        SetReadyLocked(false);
                        return;
                    }
                    if(VddaMillivolts < MinimumVddaMillivolts(SelectedScale))
                    {
                        InsufficientVddaCount++;
                        CancelStartupLocked();
                        SetReadyLocked(false);
                        return;
                    }
                    if(configurationChanged || !Ready)
                    {
                        StartStartupLocked();
                    }
                    break;
                case HoldMode:
                    // VRR detection is disabled and the bit retains its last
                    // state. Capacitor leakage/decay is an AMS-only boundary.
                    CancelStartupLocked();
                    AnalogApproximationCount++;
                    break;
                default:
                    CancelStartupLocked();
                    SetReadyLocked(false);
                    break;
                }
            }

            private void StartStartupLocked()
            {
                SetReadyLocked(false);
                startupTimer.Enabled = false;
                startupTimer.Value = 0;
                startupTimer.Limit = StartupTimeMicroseconds;
                startupTimer.Enabled = !ResetAsserted;
                StartupCount++;
                AnalogApproximationCount++;
            }

            private void CompleteStartup()
            {
                lock(locker)
                {
                    if(!ResetAsserted && VrefPinAvailable
                        && Mode == InternalMode
                        && SelectedScale <= 3
                        && VddaMillivolts >= MinimumVddaMillivolts(SelectedScale))
                    {
                        SetReadyLocked(true);
                        StartupCompletionCount++;
                    }
                }
            }

            private void CancelStartupLocked()
            {
                startupTimer.Enabled = false;
                startupTimer.Value = 0;
            }

            private void LoadFactoryTrimLocked()
            {
                if(SelectedScale <= 3)
                {
                    trim = factoryTrims[SelectedScale];
                    AutomaticTrimLoadCount++;
                }
            }

            private bool AuthorizeLocked(bool secure, bool privileged)
            {
                if(accessController == null
                    || accessController.CanAccessPeripheral(
                        VrefbufGtzc2EventInput, secure, privileged))
                {
                    return true;
                }
                SecurityViolationCount++;
                if(violationController != null)
                {
                    violationController.ReportIllegalAccess(
                        VrefbufGtzc2EventInput);
                }
                return false;
            }

            private bool BusAccessibleLocked() =>
                ClockEnabled && !ResetAsserted;

            private void ResetRegistersLocked()
            {
                control = HighImpedanceMask;
                trim = factoryTrims[0];
                startupTimer.Enabled = false;
                startupTimer.Value = 0;
                SetReadyLocked(false);
            }

            private void ResetCountersLocked()
            {
                AutomaticTrimLoadCount = 1;
                StartupCount = 0;
                StartupCompletionCount = 0;
                PackageModeViolationCount = 0;
                InsufficientVddaCount = 0;
                ReservedScaleCount = 0;
                SecurityViolationCount = 0;
                ClockGatedAccessCount = 0;
                UnsupportedAccessCount = 0;
                AnalogApproximationCount = 0;
            }

            private void SetReadyLocked(bool ready)
            {
                Ready = ready;
                ReferenceReady.Set(ready);
            }

            private static uint NominalMillivolts(uint scale)
            {
                switch(scale)
                {
                case 0: return 1500;
                case 1: return 1800;
                case 2: return 2048;
                case 3: return 2500;
                default: return 0;
                }
            }

            private static uint MinimumVddaMillivolts(uint scale)
            {
                switch(scale)
                {
                case 0: return 1800;
                case 1: return 2100;
                case 2: return 2400;
                case 3: return 2800;
                default: return UInt32.MaxValue;
                }
            }

            private readonly object locker = new object();
            private readonly LimitTimer startupTimer;
            private readonly uint[] factoryTrims;
            private readonly STM32U5_GTZC_TZSC accessController;
            private readonly STM32U5_GTZC_TZIC violationController;
            private uint control;
            private uint trim;
        }

        private readonly IBusController sysbus;
        private readonly bool secureAlias;
        private readonly bool privilegedAccess;
        private readonly PhysicalState state;

        private const long RegisterWindowSize = 0x400;
        private const long ControlStatusOffset = 0x00;
        private const long CalibrationOffset = 0x04;
        private const uint EnableMask = 1U << 0;
        private const uint HighImpedanceMask = 1U << 1;
        private const uint ReadyMask = 1U << 3;
        private const int ScaleShift = 4;
        private const uint ScaleMask = 7U << ScaleShift;
        private const uint ControlWritableMask = EnableMask
            | HighImpedanceMask | ScaleMask;
        private const uint TrimMask = 0x3FU;
        private const uint ModeMask = EnableMask | HighImpedanceMask;
        private const uint PullDownMode = 0U;
        private const uint InternalMode = EnableMask;
        private const uint ExternalMode = HighImpedanceMask;
        private const uint HoldMode = EnableMask | HighImpedanceMask;
        private const int VrefbufGtzc2EventInput = 9;
        private const int ClockEnableInput = 0;
        private const int ResetInput = 1;
    }
}
