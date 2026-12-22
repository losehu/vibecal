// STM32U575 internal SRAM target with GTZC MPCBB enforcement.
//
// The Cortex-M33 transaction context supplied by Renode carries the final
// address security attribution and privilege level. Every CPU data access is
// checked against the corresponding 512-byte MPCBB block. Debug/monitor and
// non-CPU master accesses currently have no Cortex-M context and are admitted;
// their independent master/channel security attribution remains a declared
// whole-chip gap rather than being guessed.

using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Memory;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    // Renode 1.16.1 marks only ArrayMemory instances as executable I/O in its
    // translation backend. Re-declaring IMemory makes the most-derived access
    // methods below the bus-facing implementation, while the ArrayMemory base
    // supplies the exact executable-memory marker expected by that release.
    public class STM32U5_MPCBBMemory : ArrayMemory, IMemory
    {
        public STM32U5_MPCBBMemory(IMachine machine, long size, STM32U5_MPCBB controller)
            : base(ValidateSize(size))
        {
            if(controller == null)
            {
                throw new ArgumentNullException(nameof(controller));
            }
            if(size != controller.ProtectedMemorySize)
            {
                throw new ArgumentException(
                    "SRAM size must exactly match the MPCBB block coverage",
                    nameof(size)
                );
            }

            this.controller = controller;
            sysbus = machine.GetSystemBus(this);
            SecurityViolation = new GPIO();
            PrivilegeViolation = new GPIO();
        }

        public new void Reset()
        {
            lock(locker)
            {
                Array.Clear(array, 0, array.Length);
                securityViolationCount = 0;
                privilegeViolationCount = 0;
                lastViolationOffset = 0;
                SecurityViolation.Set(false);
                PrivilegeViolation.Set(false);
            }
        }

        public new byte ReadByte(long offset)
        {
            lock(locker)
            {
                return CanAccess(offset, 1) ? array[(int)offset] : (byte)0;
            }
        }

        public new ushort ReadWord(long offset)
        {
            lock(locker)
            {
                if(!CanAccess(offset, 2))
                {
                    return 0;
                }
                return (ushort)(array[(int)offset]
                    | ((uint)array[(int)offset + 1] << 8));
            }
        }

        public new uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                if(!CanAccess(offset, 4))
                {
                    return 0;
                }
                return (uint)(array[(int)offset]
                    | ((uint)array[(int)offset + 1] << 8)
                    | ((uint)array[(int)offset + 2] << 16)
                    | ((uint)array[(int)offset + 3] << 24));
            }
        }

        public override ulong ReadQuadWord(long offset)
        {
            lock(locker)
            {
                if(!CanAccess(offset, 8))
                {
                    return 0;
                }
                return (ulong)array[(int)offset]
                    | ((ulong)array[(int)offset + 1] << 8)
                    | ((ulong)array[(int)offset + 2] << 16)
                    | ((ulong)array[(int)offset + 3] << 24)
                    | ((ulong)array[(int)offset + 4] << 32)
                    | ((ulong)array[(int)offset + 5] << 40)
                    | ((ulong)array[(int)offset + 6] << 48)
                    | ((ulong)array[(int)offset + 7] << 56);
            }
        }

        public new byte[] ReadBytes(long offset, int count, IPeripheral context = null)
        {
            if(count < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }

            lock(locker)
            {
                var result = new byte[count];
                if(CanAccess(offset, count) && count != 0)
                {
                    Array.Copy(array, offset, result, 0, count);
                }
                return result;
            }
        }

        public override void WriteByte(long offset, byte value)
        {
            lock(locker)
            {
                if(CanAccess(offset, 1))
                {
                    array[(int)offset] = value;
                }
            }
        }

        public override void WriteWord(long offset, ushort value)
        {
            lock(locker)
            {
                if(!CanAccess(offset, 2))
                {
                    return;
                }
                array[(int)offset] = (byte)value;
                array[(int)offset + 1] = (byte)(value >> 8);
            }
        }

        public override void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                if(!CanAccess(offset, 4))
                {
                    return;
                }
                array[(int)offset] = (byte)value;
                array[(int)offset + 1] = (byte)(value >> 8);
                array[(int)offset + 2] = (byte)(value >> 16);
                array[(int)offset + 3] = (byte)(value >> 24);
            }
        }

        public override void WriteQuadWord(long offset, ulong value)
        {
            lock(locker)
            {
                if(!CanAccess(offset, 8))
                {
                    return;
                }
                array[(int)offset] = (byte)value;
                array[(int)offset + 1] = (byte)(value >> 8);
                array[(int)offset + 2] = (byte)(value >> 16);
                array[(int)offset + 3] = (byte)(value >> 24);
                array[(int)offset + 4] = (byte)(value >> 32);
                array[(int)offset + 5] = (byte)(value >> 40);
                array[(int)offset + 6] = (byte)(value >> 48);
                array[(int)offset + 7] = (byte)(value >> 56);
            }
        }

        public new void WriteBytes(
            long offset,
            byte[] bytes,
            int startingIndex,
            int count,
            IPeripheral context = null)
        {
            if(bytes == null)
            {
                throw new ArgumentNullException(nameof(bytes));
            }
            if(startingIndex < 0 || count < 0
                || startingIndex > bytes.Length - count)
            {
                throw new ArgumentOutOfRangeException(nameof(startingIndex));
            }

            lock(locker)
            {
                if(CanAccess(offset, count) && count != 0)
                {
                    Array.Copy(bytes, startingIndex, array, offset, count);
                }
            }
        }

        public GPIO SecurityViolation { get; }
        public GPIO PrivilegeViolation { get; }

        // ArrayMemory's narrow reads, bulk accessors, Reset and Size are not
        // virtual in Renode 1.16.1. Explicitly remap every inherited interface
        // so SystemBus cannot silently bind an access to the unchecked base
        // implementation.
        void IPeripheral.Reset() => Reset();
        long IKnownSize.Size => Size;
        byte IBytePeripheral.ReadByte(long offset) => ReadByte(offset);
        void IBytePeripheral.WriteByte(long offset, byte value) => WriteByte(offset, value);
        ushort IWordPeripheral.ReadWord(long offset) => ReadWord(offset);
        void IWordPeripheral.WriteWord(long offset, ushort value) => WriteWord(offset, value);
        uint IDoubleWordPeripheral.ReadDoubleWord(long offset) => ReadDoubleWord(offset);
        void IDoubleWordPeripheral.WriteDoubleWord(long offset, uint value) => WriteDoubleWord(offset, value);
        ulong IQuadWordPeripheral.ReadQuadWord(long offset) => ReadQuadWord(offset);
        void IQuadWordPeripheral.WriteQuadWord(long offset, ulong value) => WriteQuadWord(offset, value);
        byte[] IMultibyteWritePeripheral.ReadBytes(long offset, int count, IPeripheral context)
            => ReadBytes(offset, count, context);
        void IMultibyteWritePeripheral.WriteBytes(
            long offset,
            byte[] bytes,
            int startingIndex,
            int count,
            IPeripheral context)
            => WriteBytes(offset, bytes, startingIndex, count, context);

        public ulong SecurityViolationCount
        {
            get
            {
                lock(locker)
                {
                    return securityViolationCount;
                }
            }
        }

        public ulong PrivilegeViolationCount
        {
            get
            {
                lock(locker)
                {
                    return privilegeViolationCount;
                }
            }
        }

        public long LastViolationOffset
        {
            get
            {
                lock(locker)
                {
                    return lastViolationOffset;
                }
            }
        }

        public new long Size => array.LongLength;

        private bool CanAccess(long offset, int width)
        {
            if(width == 0)
            {
                return offset >= 0 && offset <= array.LongLength;
            }
            if(offset < 0 || offset > array.LongLength - width)
            {
                this.NoisyLog(
                    "SRAM access outside region: offset=0x{0:X}, width={1}",
                    offset,
                    width
                );
                return false;
            }

            if(!sysbus.TryGetCurrentContextState<CortexM.ContextState>(
                out _, out var state))
            {
                return true;
            }

            var transactionSecure = (bool)state.AttributionSecure;
            var privileged = (bool)state.Privileged;
            var firstBlock = (uint)(offset / BlockSize);
            var lastBlock = (uint)((offset + width - 1) / BlockSize);
            for(var block = firstBlock; block <= lastBlock; block++)
            {
                var blockSecure = controller.IsBlockSecure(block);
                var secureDataOverride = transactionSecure
                    && !blockSecure
                    && controller.IsSecureReadWriteIllegalAccessDisabled();
                if(blockSecure != transactionSecure && !secureDataOverride)
                {
                    RecordSecurityViolation(offset, block);
                    return false;
                }
                if(controller.IsBlockPrivileged(block) && !privileged)
                {
                    RecordPrivilegeViolation(offset, block);
                    return false;
                }
            }
            return true;
        }

        private void RecordSecurityViolation(long offset, uint block)
        {
            securityViolationCount++;
            lastViolationOffset = offset;
            this.NoisyLog(
                "Blocked SRAM security violation at offset 0x{0:X}, block {1}",
                offset,
                block
            );
            SecurityViolation.Set(true);
            SecurityViolation.Set(false);
        }

        private void RecordPrivilegeViolation(long offset, uint block)
        {
            privilegeViolationCount++;
            lastViolationOffset = offset;
            this.NoisyLog(
                "Blocked SRAM privilege violation at offset 0x{0:X}, block {1}",
                offset,
                block
            );
            PrivilegeViolation.Set(true);
            PrivilegeViolation.Set(false);
        }

        private static ulong ValidateSize(long size)
        {
            if(size <= 0 || size > int.MaxValue || (size % BlockSize) != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(size));
            }
            return (ulong)size;
        }

        private readonly object locker = new object();
        private readonly STM32U5_MPCBB controller;
        private readonly IBusController sysbus;
        private ulong securityViolationCount;
        private ulong privilegeViolationCount;
        private long lastViolationOffset;

        private const int BlockSize = 0x200;
    }
}
