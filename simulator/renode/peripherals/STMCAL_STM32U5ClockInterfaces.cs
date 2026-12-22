// Strongly typed clock-tree links shared by the STM32U575 RCC and timer
// models.  RCC owns the clock mux/prescaler state and pushes every effective
// TIMxCLK transition to the one physical timer state at the register/event
// boundary that changed it.  No timer register read polls RCC to discover a
// delayed clock change.

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public interface ISTM32U5TimerClockConsumer
    {
        int TimerNumber { get; }
        void UpdateTimerClockFrequency(ulong frequency);
    }

    public interface ISTM32U5TimerClockProvider
    {
        ulong GetTimerClockFrequency(int timerNumber);
        void RegisterTimerClockConsumer(ISTM32U5TimerClockConsumer consumer);
    }

    // LPTIM register synchronization consumes its APB interface clock while
    // counting/start commands consume a separately selected kernel clock.
    // RCC therefore publishes both frequencies in one callback so a clock-tree
    // transition is observed atomically by one physical LPTIM state. Secure
    // and non-secure aliases must never register as additional consumers. A
    // zero frequency means that domain's selected source is not ready: the
    // consumer pauses that domain without consuming virtual clock edges.
    public interface ISTM32U5LPTIMClockConsumer
    {
        int LPTIMNumber { get; }
        void UpdateLPTIMClockFrequencies(ulong kernelClockFrequency,
            ulong apbClockFrequency);
    }

    public interface ISTM32U5LPTIMClockProvider
    {
        ulong GetLPTIMKernelClockFrequency(int lptimNumber);
        ulong GetLPTIMApbClockFrequency(int lptimNumber);
        void RegisterLPTIMClockConsumer(
            ISTM32U5LPTIMClockConsumer consumer);
    }

    // Watchdog-to-RCC events are hardware signals, not software register
    // writes. In particular RCC_CSR.IWDGRSTF/WWDGRSTF are read-only, while a
    // running IWDG holds the LSI oscillator on even when RCC_BDCR.LSION is 0.
    public interface ISTM32U5WatchdogRccSink
    {
        void SetIndependentWatchdogLsiForcedOn(bool forcedOn);
        void LatchWatchdogResetCause(uint rccCsrFlag);
    }

    public interface ISTM32U5WwdgClockConsumer
    {
        void UpdateWindowWatchdogPclkFrequency(ulong frequency);
    }

    public interface ISTM32U5WwdgClockProvider
    {
        ulong GetWindowWatchdogPclkFrequency();
        void RegisterWindowWatchdogClockConsumer(
            ISTM32U5WwdgClockConsumer consumer);
    }

    // AHB engines consume the live HCLK rather than a constructor-time board
    // constant. RCC pushes changes at the same virtual boundary as SWS/HPRE.
    public interface ISTM32U5HClockConsumer
    {
        void UpdateHClockFrequency(ulong frequency);
    }

    public interface ISTM32U5HClockProvider
    {
        ulong GetHClockFrequency();
        void RegisterHClockConsumer(ISTM32U5HClockConsumer consumer);
    }

    // RNG has an AHB conditioning clock plus a separately selected entropy
    // sampling clock (RCC_CCIPR2.RNGSEL). A zero kernel frequency means the
    // selected oscillator is not ready; it is a hardware state, not an error
    // in the typed link.
    public interface ISTM32U5RNGClockConsumer
    {
        void UpdateRNGClockFrequencies(ulong hclkFrequency,
            ulong rngKernelClockFrequency);
    }

    public interface ISTM32U5RNGClockProvider
    {
        ulong GetHClockFrequency();
        ulong GetRNGKernelClockFrequency();
        void RegisterRNGClockConsumer(ISTM32U5RNGClockConsumer consumer);
    }

    // RTC and TAMP are one physical backup domain. RCC publishes its complete
    // clock/reset state atomically so source changes cannot be observed with a
    // stale frequency or gate. effectiveRtcClockFrequency is zero whenever
    // RTCEN is clear or the selected oscillator is not ready. PWR.DBPR.DBP is
    // deliberately absent: PWR owns that independent write-protection level
    // and connects it to the consumer's dedicated input/API.
    public enum STM32U5RtcClockSource
    {
        None = 0,
        Lse = 1,
        Lsi = 2,
        HseDiv32 = 3,
    }

    public interface ISTM32U5BackupDomainClockConsumer
    {
        void UpdateBackupDomainClockState(
            STM32U5RtcClockSource selectedSource,
            ulong effectiveRtcClockFrequency,
            ulong pclk3Frequency,
            bool rtcEnabled,
            bool rtcApbClockEnabled,
            bool backupDomainResetAsserted);
    }

    public interface ISTM32U5BackupDomainClockProvider
    {
        STM32U5RtcClockSource GetRtcClockSource();
        ulong GetEffectiveRtcClockFrequency();
        ulong GetPclk3Frequency();
        bool GetRtcEnabled();
        bool GetRtcApbClockEnabled();
        bool GetBackupDomainResetAsserted();
        void RegisterBackupDomainClockConsumer(
            ISTM32U5BackupDomainClockConsumer consumer);
    }
}
