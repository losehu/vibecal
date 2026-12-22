// STM32U575 GTZC MPCBB programmer's-view behavior.
//
// Each SECCFGR/PRIVCFGR register describes the 32 512-byte blocks in one
// 16-KiB SRAM super-block.  CFGLOCKR1 bits and CR.GLOCK are sticky until reset.
// STM32U575 has at most 32 super-blocks per SRAM MPCBB; the family-level
// CFGLOCKR2/registers 32..51 are not implemented on this device.
// This class models those configuration, access-control and lock semantics.
// A separate state-aware SRAM target uses the programmed attributes for data
// transactions. Renode does not expose an instruction-fetch/data distinction
// in this peripheral API, so CR.SRWILADIS execute-fault fidelity remains an
// explicit limitation.

using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public class STM32U5_MPCBB : IDoubleWordPeripheral, IKnownSize
    {
        public STM32U5_MPCBB(IMachine machine, int superblocks, bool trustZoneEnabled = true)
        {
            if(superblocks < 1 || superblocks > MaximumSuperblocks)
            {
                throw new ArgumentOutOfRangeException(nameof(superblocks));
            }
            sysbus = machine.GetSystemBus(this);
            this.superblocks = superblocks;
            this.trustZoneEnabled = trustZoneEnabled;
            security = new uint[superblocks];
            privilege = new uint[superblocks];
            Reset();
        }

        public void Reset()
        {
            lock(locker)
            {
                control = 0;
                configurationLocks = 0;
                for(var index = 0; index < superblocks; index++)
                {
                    // RM0456 specifies all ones when TZEN=1 and all zeroes
                    // when TZEN=0. This platform fixes TZEN on.
                    security[index] = trustZoneEnabled ? 0xFFFFFFFFU : 0U;
                    privilege[index] = trustZoneEnabled ? 0xFFFFFFFFU : 0U;
                }
                illegalAccessCount = 0;
                restrictedBitWriteCount = 0;
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                if(offset == ControlOffset)
                {
                    if(!IsSecurePrivilegedAccess())
                    {
                        RecordIllegalAccess("read", offset);
                        return 0;
                    }
                    return control;
                }
                if(offset == ConfigurationLock1Offset)
                {
                    if(!IsSecurePrivilegedAccess())
                    {
                        RecordIllegalAccess("read", offset);
                        return 0;
                    }
                    return (uint)configurationLocks;
                }
                var securityIndex = RegisterIndex(offset, SecurityBaseOffset);
                if(securityIndex >= 0)
                {
                    return security[securityIndex];
                }
                var privilegeIndex = RegisterIndex(offset, PrivilegeBaseOffset);
                if(privilegeIndex >= 0)
                {
                    return privilege[privilegeIndex];
                }

                this.NoisyLog("Read from undefined MPCBB offset 0x{0:X}", offset);
                return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                if(offset == ControlOffset)
                {
                    if(!IsSecurePrivilegedAccess())
                    {
                        RecordIllegalAccess("write", offset);
                        return;
                    }
                    WriteControlLocked(value);
                    return;
                }
                if(offset == ConfigurationLock1Offset)
                {
                    if(!IsSecurePrivilegedAccess())
                    {
                        RecordIllegalAccess("write", offset);
                        return;
                    }
                    configurationLocks |= value;
                    configurationLocks &= ValidLockMask;
                    return;
                }
                var securityIndex = RegisterIndex(offset, SecurityBaseOffset);
                if(securityIndex >= 0)
                {
                    if(!TryGetCpuAccess(out var transactionSecure, out var privilegedAccess))
                    {
                        transactionSecure = true;
                        privilegedAccess = true;
                    }
                    if(!transactionSecure)
                    {
                        RecordIllegalAccess("write", offset);
                        return;
                    }
                    if(!IsSuperblockLockedLocked(securityIndex))
                    {
                        var writableMask = privilegedAccess
                            ? uint.MaxValue
                            : ~privilege[securityIndex];
                        var oldValue = security[securityIndex];
                        security[securityIndex] = (oldValue & ~writableMask)
                            | (value & writableMask);
                        restrictedBitWriteCount += CountChangedRestrictedBits(
                            oldValue,
                            value,
                            ~writableMask
                        );
                    }
                    else
                    {
                        this.NoisyLog("Ignoring write to locked MPCBB SECCFGR{0}", securityIndex);
                    }
                    return;
                }
                var privilegeIndex = RegisterIndex(offset, PrivilegeBaseOffset);
                if(privilegeIndex >= 0)
                {
                    if(!TryGetCpuAccess(out var transactionSecure, out var privilegedAccess))
                    {
                        transactionSecure = true;
                        privilegedAccess = true;
                    }
                    if(!privilegedAccess)
                    {
                        RecordIllegalAccess("write", offset);
                        return;
                    }
                    if(!IsSuperblockLockedLocked(privilegeIndex))
                    {
                        var writableMask = transactionSecure
                            ? uint.MaxValue
                            : ~security[privilegeIndex];
                        var oldValue = privilege[privilegeIndex];
                        privilege[privilegeIndex] = (oldValue & ~writableMask)
                            | (value & writableMask);
                        restrictedBitWriteCount += CountChangedRestrictedBits(
                            oldValue,
                            value,
                            ~writableMask
                        );
                    }
                    else
                    {
                        this.NoisyLog("Ignoring write to locked MPCBB PRIVCFGR{0}", privilegeIndex);
                    }
                    return;
                }

                this.NoisyLog("Write to undefined MPCBB offset 0x{0:X}: 0x{1:X8}", offset, value);
            }
        }

        public bool IsBlockSecure(uint blockIndex)
        {
            lock(locker)
            {
                ValidateBlockIndex(blockIndex);
                // CR.INVSECSTATE affects only the RCC-side SRAM clock-security
                // attribute.  It does not invert the block attributes.
                return (security[blockIndex / 32] & (1U << (int)(blockIndex % 32))) != 0;
            }
        }

        public bool IsSramClockSecure()
        {
            lock(locker)
            {
                var hasSecureBlock = false;
                for(var index = 0; index < superblocks; index++)
                {
                    if(security[index] != 0)
                    {
                        hasSecureBlock = true;
                        break;
                    }
                }
                return (control & InvertSecurityState) != 0
                    ? !hasSecureBlock
                    : hasSecureBlock;
            }
        }

        public bool IsBlockPrivileged(uint blockIndex)
        {
            lock(locker)
            {
                ValidateBlockIndex(blockIndex);
                return (privilege[blockIndex / 32] & (1U << (int)(blockIndex % 32))) != 0;
            }
        }

        public bool IsSuperblockLocked(uint superblockIndex)
        {
            lock(locker)
            {
                if(superblockIndex >= superblocks)
                {
                    throw new ArgumentOutOfRangeException(nameof(superblockIndex));
                }
                return IsSuperblockLockedLocked((int)superblockIndex);
            }
        }

        public bool IsSecureReadWriteIllegalAccessDisabled()
        {
            lock(locker)
            {
                return (control & SecureReadWriteIllegalDisable) != 0;
            }
        }

        public ulong IllegalAccessCount
        {
            get
            {
                lock(locker)
                {
                    return illegalAccessCount;
                }
            }
        }

        public ulong RestrictedBitWriteCount
        {
            get
            {
                lock(locker)
                {
                    return restrictedBitWriteCount;
                }
            }
        }

        public uint BlockCount => (uint)(superblocks * BlocksPerSuperblock);

        public long ProtectedMemorySize => (long)BlockCount * BlockSize;

        public long Size => RegisterWindowSize;

        private void WriteControlLocked(uint value)
        {
            if((control & GlobalLock) != 0)
            {
                this.NoisyLog("Ignoring write to globally locked MPCBB control register");
                return;
            }
            control = value & ControlMask;
        }

        private bool IsSecurePrivilegedAccess()
        {
            return !TryGetCpuAccess(out var transactionSecure, out var privilegedAccess)
                || (transactionSecure && privilegedAccess);
        }

        private bool TryGetCpuAccess(out bool transactionSecure, out bool privilegedAccess)
        {
            transactionSecure = true;
            privilegedAccess = true;
            if(!sysbus.TryGetCurrentContextState<CortexM.ContextState>(out _, out var state))
            {
                // Monitor/debug accesses and non-CPU bus masters do not carry
                // Cortex-M context. Keep them observable for test/debug; DMA
                // security attribution is outside this MPCBB register model.
                return false;
            }
            transactionSecure = (bool)state.AttributionSecure;
            privilegedAccess = (bool)state.Privileged;
            return true;
        }

        private void RecordIllegalAccess(string operation, long offset)
        {
            illegalAccessCount++;
            this.NoisyLog(
                "Blocked illegal MPCBB {0} at offset 0x{1:X}",
                operation,
                offset
            );
        }

        private static uint CountChangedRestrictedBits(uint oldValue, uint newValue, uint restrictedMask)
        {
            var value = (oldValue ^ newValue) & restrictedMask;
            uint count = 0;
            while(value != 0)
            {
                value &= value - 1;
                count++;
            }
            return count;
        }

        private int RegisterIndex(long offset, long baseOffset)
        {
            var relative = offset - baseOffset;
            if(relative < 0 || (relative & 0x3) != 0)
            {
                return -1;
            }
            var index = (int)(relative / 4);
            return index < superblocks ? index : -1;
        }

        private bool IsSuperblockLockedLocked(int index)
        {
            return (configurationLocks & (1UL << index)) != 0;
        }

        private void ValidateBlockIndex(uint blockIndex)
        {
            if(blockIndex >= (uint)(superblocks * BlocksPerSuperblock))
            {
                throw new ArgumentOutOfRangeException(nameof(blockIndex));
            }
        }

        private uint ValidLockMask => superblocks == MaximumSuperblocks
            ? uint.MaxValue
            : (1U << superblocks) - 1U;

        private readonly object locker = new object();
        private readonly IBusController sysbus;
        private readonly int superblocks;
        private readonly bool trustZoneEnabled;
        private readonly uint[] security;
        private readonly uint[] privilege;
        private uint control;
        private uint configurationLocks;
        private ulong illegalAccessCount;
        private ulong restrictedBitWriteCount;

        private const int MaximumSuperblocks = 32;
        private const int BlocksPerSuperblock = 32;
        private const int BlockSize = 0x200;
        private const long RegisterWindowSize = 0x400;
        private const long ControlOffset = 0x000;
        private const long ConfigurationLock1Offset = 0x010;
        private const long SecurityBaseOffset = 0x100;
        private const long PrivilegeBaseOffset = 0x200;
        private const uint GlobalLock = 1U << 0;
        private const uint InvertSecurityState = 1U << 30;
        private const uint SecureReadWriteIllegalDisable = 1U << 31;
        private const uint ControlMask = GlobalLock | InvertSecurityState
            | SecureReadWriteIllegalDisable;
    }
}
