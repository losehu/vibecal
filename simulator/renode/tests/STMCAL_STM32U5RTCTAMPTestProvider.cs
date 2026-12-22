// Standalone-only RCC-side source for exercising the typed backup-domain
// contract. Production RCC implements the same interface; this fixture owns
// no RTC/TAMP state and performs no polling.

using System;

using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals;
using Antmicro.Renode.Peripherals.STMCAL;

namespace Antmicro.Renode.Peripherals.STMCAL.Tests
{
    public sealed class STM32U5_BackupDomainClockTestProvider : IPeripheral,
        ISTM32U5BackupDomainClockProvider
    {
        public STM32U5_BackupDomainClockTestProvider(
            int selectedSource = 1,
            ulong effectiveRtcClockFrequency = 256,
            ulong pclk3Frequency = 1000000,
            bool rtcEnabled = true,
            bool rtcApbClockEnabled = true,
            bool backupDomainResetAsserted = false)
        {
            if(selectedSource < 0 || selectedSource > 3)
            {
                throw new ConstructionException(
                    "RTC test-provider source must be 0..3");
            }
            source = (STM32U5RtcClockSource)selectedSource;
            rtcFrequency = effectiveRtcClockFrequency;
            pclkFrequency = pclk3Frequency;
            this.rtcEnabled = rtcEnabled;
            apbEnabled = rtcApbClockEnabled;
            resetAsserted = backupDomainResetAsserted;
        }

        public void Reset()
        {
            PushState();
        }

        public STM32U5RtcClockSource GetRtcClockSource() { return source; }
        public ulong GetEffectiveRtcClockFrequency() { return rtcFrequency; }
        public ulong GetPclk3Frequency() { return pclkFrequency; }
        public bool GetRtcEnabled() { return rtcEnabled; }
        public bool GetRtcApbClockEnabled() { return apbEnabled; }
        public bool GetBackupDomainResetAsserted() { return resetAsserted; }

        public void RegisterBackupDomainClockConsumer(
            ISTM32U5BackupDomainClockConsumer consumer)
        {
            if(consumer == null) throw new ArgumentNullException(nameof(consumer));
            if(this.consumer != null
                && !Object.ReferenceEquals(this.consumer, consumer))
            {
                throw new ConstructionException(
                    "RTC test provider already has a physical consumer");
            }
            this.consumer = consumer;
            PushState();
        }

        private void PushState()
        {
            if(consumer == null) return;
            consumer.UpdateBackupDomainClockState(source, rtcFrequency,
                pclkFrequency, rtcEnabled, apbEnabled, resetAsserted);
        }

        private readonly STM32U5RtcClockSource source;
        private readonly ulong rtcFrequency;
        private readonly ulong pclkFrequency;
        private readonly bool rtcEnabled;
        private readonly bool apbEnabled;
        private readonly bool resetAsserted;
        private ISTM32U5BackupDomainClockConsumer consumer;
    }
}
