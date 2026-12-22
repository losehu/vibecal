// STM32U575 GPDMA1 programmer-visible transfer model.
//
// This implements the 16 channel register files, flags/clears/interrupts,
// software-requested memory copies and peripheral-source hardware requests.
// Transfers are performed through Renode's system bus and DmaEngine; there are
// no firmware-address hooks or direct writes into firmware state. Arbitration,
// FIFO timing/data packing, linked lists, 2D/repeated blocks, security
// enforcement and bus cycle timing remain explicit gaps, so this model is
// behavioral-partial.

using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.DMA;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public class STM32U5_GPDMA1 : IDoubleWordPeripheral, IKnownSize, IGPIOReceiver
    {
        public STM32U5_GPDMA1(IMachine machine)
        {
            engine = new DmaEngine(machine.GetSystemBus(this));
            for(var index = 0; index < ChannelCount; index++)
            {
                channels[index] = new Channel();
                irqs[index] = new GPIO();
            }
            Reset();
        }

        public void Reset()
        {
            lock(locker)
            {
                secureConfiguration = 0;
                privilegedConfiguration = 0;
                configurationLock = 0;
                Array.Clear(requestLevels, 0, requestLevels.Length);
                Array.Clear(servicingRequests, 0, servicingRequests.Length);
                for(var index = 0; index < ChannelCount; index++)
                {
                    ResetChannelLocked(channels[index]);
                }
                UpdateInterruptsLocked();
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                switch((GlobalRegisters)offset)
                {
                case GlobalRegisters.SecureConfiguration:
                    return secureConfiguration;
                case GlobalRegisters.PrivilegedConfiguration:
                    return privilegedConfiguration;
                case GlobalRegisters.ConfigurationLock:
                    return configurationLock;
                case GlobalRegisters.NonSecureMaskedInterruptStatus:
                    return GetMaskedInterruptStatusLocked(secure: false);
                case GlobalRegisters.SecureMaskedInterruptStatus:
                    return GetMaskedInterruptStatusLocked(secure: true);
                default:
                    break;
                }

                if(!TryDecodeChannelOffset(offset, out var channelIndex, out var channelOffset))
                {
                    return 0;
                }
                return ReadChannelRegisterLocked(channelIndex, channelOffset);
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                switch((GlobalRegisters)offset)
                {
                case GlobalRegisters.SecureConfiguration:
                    secureConfiguration = MergeUnlockedConfiguration(
                        secureConfiguration, value);
                    UpdateInterruptsLocked();
                    return;
                case GlobalRegisters.PrivilegedConfiguration:
                    privilegedConfiguration = MergeUnlockedConfiguration(
                        privilegedConfiguration, value);
                    return;
                case GlobalRegisters.ConfigurationLock:
                    configurationLock |= value & ChannelMask;
                    return;
                case GlobalRegisters.NonSecureMaskedInterruptStatus:
                case GlobalRegisters.SecureMaskedInterruptStatus:
                    this.NoisyLog("Ignoring write to read-only GPDMA status offset 0x{0:X}", offset);
                    return;
                default:
                    break;
                }

                if(!TryDecodeChannelOffset(offset, out var channelIndex, out var channelOffset))
                {
                    this.NoisyLog("Write to reserved GPDMA offset 0x{0:X}: 0x{1:X8}", offset, value);
                    return;
                }
                WriteChannelRegisterLocked(channelIndex, channelOffset, value);
            }
        }

        public void OnGPIO(int number, bool value)
        {
            if(number < 0 || number >= RequestCount)
            {
                this.Log(LogLevel.Warning, "Ignoring GPDMA request {0}; valid REQSEL range is 0..127", number);
                return;
            }

            lock(locker)
            {
                requestLevels[number] = value;
                if(value)
                {
                    ServiceHardwareRequestLocked(number);
                }
            }
        }

        // Read-only topology diagnostic: production integration regressions
        // use this to prove that a peripheral output reaches the documented
        // DMAMUX request selector. It does not acknowledge or synthesize a
        // transfer request.
        public bool GetRequestLevel(int number)
        {
            if(number < 0 || number >= RequestCount)
            {
                throw new ArgumentOutOfRangeException(nameof(number));
            }
            lock(locker)
            {
                return requestLevels[number];
            }
        }

        public long Size => RegisterWindowSize;

        public GPIO IRQ0 => irqs[0];
        public GPIO IRQ1 => irqs[1];
        public GPIO IRQ2 => irqs[2];
        public GPIO IRQ3 => irqs[3];
        public GPIO IRQ4 => irqs[4];
        public GPIO IRQ5 => irqs[5];
        public GPIO IRQ6 => irqs[6];
        public GPIO IRQ7 => irqs[7];
        public GPIO IRQ8 => irqs[8];
        public GPIO IRQ9 => irqs[9];
        public GPIO IRQ10 => irqs[10];
        public GPIO IRQ11 => irqs[11];
        public GPIO IRQ12 => irqs[12];
        public GPIO IRQ13 => irqs[13];
        public GPIO IRQ14 => irqs[14];
        public GPIO IRQ15 => irqs[15];

        private uint ReadChannelRegisterLocked(int channelIndex, long offset)
        {
            var channel = channels[channelIndex];
            switch((ChannelRegisters)offset)
            {
            case ChannelRegisters.LinkedListBaseAddress:
                return channel.LinkedListBaseAddress;
            case ChannelRegisters.FlagClear:
                return 0;
            case ChannelRegisters.Status:
                return channel.Status;
            case ChannelRegisters.Control:
                return channel.Control & ~ControlReset;
            case ChannelRegisters.Transfer1:
                return channel.Transfer1;
            case ChannelRegisters.Transfer2:
                return channel.Transfer2;
            case ChannelRegisters.Block1:
                return channel.Block1;
            case ChannelRegisters.SourceAddress:
                return channel.SourceAddress;
            case ChannelRegisters.DestinationAddress:
                return channel.DestinationAddress;
            case ChannelRegisters.Transfer3:
                return channelIndex >= TwoDimensionalFirstChannel ? channel.Transfer3 : 0;
            case ChannelRegisters.Block2:
                return channelIndex >= TwoDimensionalFirstChannel ? channel.Block2 : 0;
            case ChannelRegisters.LinkedListAddress:
                return channel.LinkedListAddress;
            default:
                return 0;
            }
        }

        private void WriteChannelRegisterLocked(int channelIndex, long offset, uint value)
        {
            var channel = channels[channelIndex];
            switch((ChannelRegisters)offset)
            {
            case ChannelRegisters.FlagClear:
                channel.Status &= ~(value & EventFlagMask);
                UpdateInterruptsLocked();
                return;
            case ChannelRegisters.Status:
                this.NoisyLog("Ignoring write to read-only GPDMA channel {0} status", channelIndex);
                return;
            case ChannelRegisters.Control:
                WriteControlLocked(channelIndex, value);
                return;
            default:
                break;
            }

            if((channel.Control & ControlEnable) != 0)
            {
                this.NoisyLog(
                    "Ignoring configuration write while GPDMA channel {0} is enabled: offset=0x{1:X}",
                    channelIndex, offset);
                return;
            }

            switch((ChannelRegisters)offset)
            {
            case ChannelRegisters.LinkedListBaseAddress:
                channel.LinkedListBaseAddress = value & 0xFFFF0000U;
                break;
            case ChannelRegisters.Transfer1:
                channel.Transfer1 = value & Transfer1Mask;
                break;
            case ChannelRegisters.Transfer2:
                channel.Transfer2 = value & Transfer2Mask;
                break;
            case ChannelRegisters.Block1:
                channel.Block1 = value & (channelIndex >= TwoDimensionalFirstChannel
                    ? AlternateBlock1Mask : Block1Mask);
                break;
            case ChannelRegisters.SourceAddress:
                channel.SourceAddress = value;
                break;
            case ChannelRegisters.DestinationAddress:
                channel.DestinationAddress = value;
                break;
            case ChannelRegisters.Transfer3:
                if(channelIndex >= TwoDimensionalFirstChannel)
                {
                    channel.Transfer3 = value & Transfer3Mask;
                }
                break;
            case ChannelRegisters.Block2:
                if(channelIndex >= TwoDimensionalFirstChannel)
                {
                    channel.Block2 = value;
                }
                break;
            case ChannelRegisters.LinkedListAddress:
                channel.LinkedListAddress = value & LinkedListAddressMask;
                break;
            default:
                this.NoisyLog(
                    "Write to reserved GPDMA channel {0} offset 0x{1:X}: 0x{2:X8}",
                    channelIndex, offset, value);
                break;
            }
        }

        private void WriteControlLocked(int channelIndex, uint value)
        {
            var channel = channels[channelIndex];
            if((value & ControlReset) != 0)
            {
                // CxCR.RESET resets the FIFO/internal execution state and
                // deasserts EN/SUSP. It is not a peripheral-reset command:
                // programmed transfer registers and event flags remain until
                // software rewrites or clears them. When already enabled,
                // other configuration fields in the same write are ignored.
                var enabledAtReset = (channel.Control & ControlEnable) != 0;
                channel.Control = (enabledAtReset ? channel.Control : value)
                    & ControlStoredMask & ~(ControlEnable | ControlSuspend);
                channel.Status = (channel.Status & EventFlagMask) | StatusIdle;
                channel.OriginalBlockSize = 0;
                channel.HalfTransferReported = false;
                UpdateInterruptsLocked();
                return;
            }

            var wasEnabled = (channel.Control & ControlEnable) != 0;
            if(wasEnabled)
            {
                // Interrupt enables and SUSP remain writable while active;
                // EN=0 writes and static configuration changes are ignored.
                var previousSuspend = (channel.Control & ControlSuspend) != 0;
                channel.Control = (channel.Control & ~(EventFlagMask | ControlSuspend))
                    | (value & (EventFlagMask | ControlSuspend));
                var suspended = (channel.Control & ControlSuspend) != 0;
                if(suspended && !previousSuspend)
                {
                    channel.Status |= StatusIdle | StatusSuspended;
                }
                else if(!suspended && previousSuspend)
                {
                    channel.Status &= ~StatusIdle;
                    var request = (int)(channel.Transfer2 & Transfer2RequestSelectionMask);
                    if((channel.Transfer2 & Transfer2SoftwareRequest) == 0
                        && requestLevels[request])
                    {
                        ServiceHardwareRequestLocked(request);
                    }
                }
                UpdateInterruptsLocked();
                return;
            }

            channel.Control = value & ControlStoredMask;
            if((channel.Control & ControlEnable) != 0)
            {
                EnableChannelLocked(channelIndex);
            }
            UpdateInterruptsLocked();
        }

        private void EnableChannelLocked(int channelIndex)
        {
            var channel = channels[channelIndex];
            channel.OriginalBlockSize = channel.Block1 & BlockBytesMask;
            channel.HalfTransferReported = false;

            if(!ValidateChannelLocked(channelIndex, out var errorFlag))
            {
                FailChannelLocked(channel, errorFlag);
                return;
            }

            channel.Status &= ~StatusIdle;
            if((channel.Transfer2 & Transfer2SoftwareRequest) != 0)
            {
                ExecuteBytesLocked(channel, channel.Block1 & BlockBytesMask);
                return;
            }

            var request = (int)(channel.Transfer2 & Transfer2RequestSelectionMask);
            if(requestLevels[request])
            {
                ServiceHardwareRequestLocked(request);
            }
        }

        private bool ValidateChannelLocked(int channelIndex, out uint errorFlag)
        {
            var channel = channels[channelIndex];
            errorFlag = StatusUserSettingError;

            var sourceWidthCode = (int)(channel.Transfer1 & Transfer1SourceWidthMask);
            var destinationWidthCode = (int)((channel.Transfer1 & Transfer1DestinationWidthMask)
                >> Transfer1DestinationWidthShift);
            if(sourceWidthCode == 3 || destinationWidthCode == 3)
            {
                return false;
            }

            var sourceWidth = 1U << sourceWidthCode;
            var destinationWidth = 1U << destinationWidthCode;
            var blockBytes = channel.Block1 & BlockBytesMask;
            if(blockBytes == 0 || sourceWidth != destinationWidth
                || (blockBytes % sourceWidth) != 0
                || (channel.SourceAddress % sourceWidth) != 0
                || (channel.DestinationAddress % destinationWidth) != 0)
            {
                return false;
            }

            // Decrement addressing, byte/half-word exchange and linked-list or
            // 2D/repeated execution are not silently approximated.
            if((channel.Block1 & (BlockSourceDecrement | BlockDestinationDecrement)) != 0
                || (channel.Transfer1 & UnsupportedDataTransformMask) != 0)
            {
                return false;
            }

            if(channel.LinkedListAddress != 0 || channel.LinkedListBaseAddress != 0)
            {
                errorFlag = StatusUpdateLinkError;
                return false;
            }
            if(channelIndex >= TwoDimensionalFirstChannel
                && ((channel.Block1 & BlockRepeatCountMask) != 0
                    || channel.Transfer3 != 0 || channel.Block2 != 0))
            {
                return false;
            }
            return true;
        }

        private void ServiceHardwareRequestLocked(int request)
        {
            if(servicingRequests[request])
            {
                return;
            }

            servicingRequests[request] = true;
            try
            {
                var selectedChannel = -1;
                for(var index = 0; index < ChannelCount; index++)
                {
                    var channel = channels[index];
                    if((channel.Control & (ControlEnable | ControlSuspend)) != ControlEnable
                        || (channel.Transfer2 & Transfer2SoftwareRequest) != 0
                        || (channel.Transfer2 & Transfer2RequestSelectionMask) != (uint)request)
                    {
                        continue;
                    }
                    if(selectedChannel >= 0)
                    {
                        this.Log(LogLevel.Warning,
                            "Multiple active GPDMA channels select request {0}; STM32U5 declares this unsupported",
                            request);
                        break;
                    }
                    selectedChannel = index;
                }

                if(selectedChannel < 0)
                {
                    return;
                }

                var selected = channels[selectedChannel];
                var remaining = selected.Block1 & BlockBytesMask;
                var sourceWidth = 1U << (int)(selected.Transfer1 & Transfer1SourceWidthMask);
                var destinationWidth = 1U << (int)((selected.Transfer1
                    & Transfer1DestinationWidthMask) >> Transfer1DestinationWidthShift);
                uint bytes;
                if((selected.Transfer2 & Transfer2BlockRequest) != 0)
                {
                    bytes = remaining;
                }
                else if((selected.Transfer2 & Transfer2DestinationRequest) == 0)
                {
                    var sourceBurstBeats = ((selected.Transfer1 >> Transfer1SourceBurstShift)
                        & Transfer1BurstLengthMask) + 1U;
                    bytes = Math.Min(remaining, sourceBurstBeats * sourceWidth);
                }
                else
                {
                    var destinationBurstBeats = ((selected.Transfer1
                        >> Transfer1DestinationBurstShift) & Transfer1BurstLengthMask) + 1U;
                    bytes = Math.Min(remaining, destinationBurstBeats * destinationWidth);
                }
                ExecuteBytesLocked(selected, bytes);
            }
            finally
            {
                servicingRequests[request] = false;
            }
        }

        private void ExecuteBytesLocked(Channel channel, uint bytes)
        {
            var remaining = channel.Block1 & BlockBytesMask;
            bytes = Math.Min(bytes, remaining);
            if(bytes == 0)
            {
                return;
            }

            var sourceWidthCode = (int)(channel.Transfer1 & Transfer1SourceWidthMask);
            var destinationWidthCode = (int)((channel.Transfer1 & Transfer1DestinationWidthMask)
                >> Transfer1DestinationWidthShift);
            try
            {
                var request = new Request(
                    channel.SourceAddress,
                    channel.DestinationAddress,
                    (int)bytes,
                    ToTransferType(sourceWidthCode),
                    ToTransferType(destinationWidthCode),
                    (channel.Transfer1 & Transfer1SourceIncrement) != 0,
                    (channel.Transfer1 & Transfer1DestinationIncrement) != 0);
                var response = engine.IssueCopy(request);
                channel.SourceAddress = (uint)response.ReadAddress.Value;
                channel.DestinationAddress = (uint)response.WriteAddress.Value;
            }
            catch(Exception exception)
            {
                this.Log(LogLevel.Warning, "GPDMA bus transfer failed: {0}", exception.Message);
                FailChannelLocked(channel, StatusDataTransferError);
                UpdateInterruptsLocked();
                return;
            }

            remaining -= bytes;
            channel.Block1 = (channel.Block1 & ~BlockBytesMask) | remaining;
            var transferred = channel.OriginalBlockSize - remaining;
            var halfThreshold = (channel.OriginalBlockSize + 1U) / 2U;
            if(!channel.HalfTransferReported && transferred >= halfThreshold)
            {
                channel.Status |= StatusHalfTransfer;
                channel.HalfTransferReported = true;
            }

            if(remaining == 0)
            {
                channel.Status |= StatusTransferComplete | StatusIdle;
                channel.Control &= ~(ControlEnable | ControlSuspend);
            }
            UpdateInterruptsLocked();
        }

        private void FailChannelLocked(Channel channel, uint errorFlag)
        {
            channel.Status |= errorFlag | StatusIdle;
            channel.Control &= ~(ControlEnable | ControlSuspend);
        }

        private void ResetChannelLocked(Channel channel)
        {
            channel.LinkedListBaseAddress = 0;
            channel.Status = StatusIdle;
            channel.Control = 0;
            channel.Transfer1 = 0;
            channel.Transfer2 = 0;
            channel.Block1 = 0;
            channel.SourceAddress = 0;
            channel.DestinationAddress = 0;
            channel.Transfer3 = 0;
            channel.Block2 = 0;
            channel.LinkedListAddress = 0;
            channel.OriginalBlockSize = 0;
            channel.HalfTransferReported = false;
        }

        private uint GetMaskedInterruptStatusLocked(bool secure)
        {
            uint result = 0;
            for(var index = 0; index < ChannelCount; index++)
            {
                var isSecure = (secureConfiguration & (1U << index)) != 0;
                if(isSecure == secure && IsInterruptAsserted(channels[index]))
                {
                    result |= 1U << index;
                }
            }
            return result;
        }

        private void UpdateInterruptsLocked()
        {
            for(var index = 0; index < ChannelCount; index++)
            {
                irqs[index].Set(IsInterruptAsserted(channels[index]));
            }
        }

        private static bool IsInterruptAsserted(Channel channel)
        {
            return (channel.Status & channel.Control & EventFlagMask) != 0;
        }

        private uint MergeUnlockedConfiguration(uint current, uint value)
        {
            uint enabledChannels = 0;
            for(var index = 0; index < ChannelCount; index++)
            {
                if((channels[index].Control & ControlEnable) != 0)
                {
                    enabledChannels |= 1U << index;
                }
            }
            // RM0456 makes each security/privilege bit read-only both after
            // RCFGLOCKR is set and for the lifetime of an enabled channel.
            var unlocked = ~(configurationLock | enabledChannels) & ChannelMask;
            return (current & ~unlocked) | (value & unlocked);
        }

        private static TransferType ToTransferType(int widthCode)
        {
            switch(widthCode)
            {
            case 0:
                return TransferType.Byte;
            case 1:
                return TransferType.Word;
            default:
                return TransferType.DoubleWord;
            }
        }

        private static bool TryDecodeChannelOffset(
            long offset, out int channelIndex, out long channelOffset)
        {
            var relative = offset - ChannelBase;
            if(relative < 0)
            {
                channelIndex = -1;
                channelOffset = -1;
                return false;
            }
            channelIndex = (int)(relative / ChannelStride);
            channelOffset = relative % ChannelStride;
            return channelIndex >= 0 && channelIndex < ChannelCount;
        }

        private readonly object locker = new object();
        private readonly DmaEngine engine;
        private readonly Channel[] channels = new Channel[ChannelCount];
        private readonly GPIO[] irqs = new GPIO[ChannelCount];
        private readonly bool[] requestLevels = new bool[RequestCount];
        private readonly bool[] servicingRequests = new bool[RequestCount];
        private uint secureConfiguration;
        private uint privilegedConfiguration;
        private uint configurationLock;

        private const int ChannelCount = 16;
        private const int RequestCount = 128;
        private const int TwoDimensionalFirstChannel = 12;
        private const long RegisterWindowSize = 0x1000;
        private const long ChannelBase = 0x50;
        private const long ChannelStride = 0x80;
        private const uint ChannelMask = 0x0000FFFFU;

        private const uint StatusIdle = 1U << 0;
        private const uint StatusTransferComplete = 1U << 8;
        private const uint StatusHalfTransfer = 1U << 9;
        private const uint StatusDataTransferError = 1U << 10;
        private const uint StatusUpdateLinkError = 1U << 11;
        private const uint StatusUserSettingError = 1U << 12;
        private const uint StatusSuspended = 1U << 13;
        private const uint EventFlagMask = 0x00007F00U;

        private const uint ControlEnable = 1U << 0;
        private const uint ControlReset = 1U << 1;
        private const uint ControlSuspend = 1U << 2;
        private const uint ControlLinkStepMode = 1U << 16;
        private const uint ControlLinkedListPort = 1U << 17;
        private const uint ControlPriorityMask = 3U << 22;
        private const uint ControlStoredMask = ControlEnable | ControlSuspend
            | EventFlagMask | ControlLinkStepMode | ControlLinkedListPort
            | ControlPriorityMask;

        private const uint Transfer1SourceWidthMask = 3U << 0;
        private const uint Transfer1SourceIncrement = 1U << 3;
        private const int Transfer1SourceBurstShift = 4;
        private const uint Transfer1DestinationWidthMask = 3U << 16;
        private const int Transfer1DestinationWidthShift = 16;
        private const uint Transfer1DestinationIncrement = 1U << 19;
        private const int Transfer1DestinationBurstShift = 20;
        private const uint Transfer1BurstLengthMask = 0x3FU;
        private const uint UnsupportedDataTransformMask = (3U << 11)
            | (1U << 13) | (1U << 26) | (1U << 27);
        private const uint Transfer1Mask = 0xCFFBFBFBU;

        private const uint Transfer2RequestSelectionMask = 0x7FU;
        private const uint Transfer2SoftwareRequest = 1U << 9;
        private const uint Transfer2DestinationRequest = 1U << 10;
        private const uint Transfer2BlockRequest = 1U << 11;
        private const uint Transfer2Mask = 0xC33FCE7FU;

        private const uint BlockBytesMask = 0x0000FFFFU;
        private const uint Block1Mask = BlockBytesMask;
        private const uint BlockRepeatCountMask = 0x07FF0000U;
        private const uint BlockSourceDecrement = 1U << 28;
        private const uint BlockDestinationDecrement = 1U << 29;
        private const uint AlternateBlock1Mask = BlockBytesMask | BlockRepeatCountMask
            | BlockSourceDecrement | BlockDestinationDecrement | (3U << 30);
        private const uint Transfer3Mask = 0x1FFF1FFFU;
        private const uint LinkedListAddressMask = 0xFE00FFFCU;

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
            public uint Transfer3;
            public uint Block2;
            public uint LinkedListAddress;
            public uint OriginalBlockSize;
            public bool HalfTransferReported;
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
            Transfer3 = 0x54,
            Block2 = 0x58,
            LinkedListAddress = 0x7C,
        }
    }
}
