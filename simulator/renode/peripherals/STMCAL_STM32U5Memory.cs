// STM32U575 immutable information-memory regions.
//
// RM0456 defines the programmer-visible apertures and the electronic-signature
// registers, but ST does not publish the STM32U575 Boot ROM/RSS image and a
// physical UID is unique to one die.  The generic read-only region therefore
// returns an explicit unavailable/erased fill value instead of inventing ROM
// code, while STM32U5_DeviceInformation exposes only values that are known for
// the selected part plus a conspicuously synthetic, configurable simulation
// UID.  Guest writes are ignored, as they are on silicon.

using System;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public class STM32U5_ReadOnlyRegion : IBytePeripheral, IWordPeripheral,
        IDoubleWordPeripheral, IKnownSize
    {
        public STM32U5_ReadOnlyRegion(long size, byte fillByte = 0xFF)
        {
            if(size <= 0 || size > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(size));
            }

            data = new byte[(int)size];
            for(var index = 0; index < data.Length; index++)
            {
                data[index] = fillByte;
            }
        }

        // ROM and OTP contents survive an MCU reset.  OTP programming will be
        // connected to the FLASH controller when that controller gains real
        // program/erase behavior; direct bus writes must never modify it.
        public void Reset()
        {
        }

        public byte ReadByte(long offset)
        {
            return IsValid(offset, 1) ? data[(int)offset] : (byte)0;
        }

        public ushort ReadWord(long offset)
        {
            return (ushort)(ReadByte(offset) | (ReadByte(offset + 1) << 8));
        }

        public uint ReadDoubleWord(long offset)
        {
            return (uint)(ReadByte(offset)
                | (ReadByte(offset + 1) << 8)
                | (ReadByte(offset + 2) << 16)
                | (ReadByte(offset + 3) << 24));
        }

        public void WriteByte(long offset, byte value)
        {
            IgnoreWrite(offset, value, 1);
        }

        public void WriteWord(long offset, ushort value)
        {
            IgnoreWrite(offset, value, 2);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            IgnoreWrite(offset, value, 4);
        }

        public long Size => data.LongLength;

        private bool IsValid(long offset, int width)
        {
            if(offset >= 0 && offset <= data.LongLength - width)
            {
                return true;
            }

            this.NoisyLog("Read outside read-only region: offset=0x{0:X}, width={1}",
                offset, width);
            return false;
        }

        private void IgnoreWrite(long offset, ulong value, int width)
        {
            this.NoisyLog(
                "Ignoring guest write to immutable region: offset=0x{0:X}, width={1}, value=0x{2:X}",
                offset, width, value);
        }

        private readonly byte[] data;
    }

    public class STM32U5_DeviceInformation : IBytePeripheral, IWordPeripheral,
        IDoubleWordPeripheral, IKnownSize
    {
        public STM32U5_DeviceInformation(
            uint uidWord0 = SimulationUidWord0,
            uint uidWord1 = SimulationUidWord1,
            uint uidWord2 = SimulationUidWord2,
            uint packageCode = Lqfp64SmpsPackageCode,
            uint flashSizeKiB = U575RiFlashSizeKiB)
        {
            data = new byte[InformationWindowSize];
            ResetUnspecifiedFactoryData();
            SetUID(uidWord0, uidWord1, uidWord2);
            SetPartInformation(packageCode, flashSizeKiB);
        }

        // Electronic-signature values are factory data and survive MCU reset.
        public void Reset()
        {
        }

        public byte ReadByte(long offset)
        {
            return IsValid(offset, 1) ? data[(int)offset] : (byte)0;
        }

        public ushort ReadWord(long offset)
        {
            return (ushort)(ReadByte(offset) | (ReadByte(offset + 1) << 8));
        }

        public uint ReadDoubleWord(long offset)
        {
            return (uint)(ReadByte(offset)
                | (ReadByte(offset + 1) << 8)
                | (ReadByte(offset + 2) << 16)
                | (ReadByte(offset + 3) << 24));
        }

        public void WriteByte(long offset, byte value)
        {
            IgnoreWrite(offset, value, 1);
        }

        public void WriteWord(long offset, ushort value)
        {
            IgnoreWrite(offset, value, 2);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            IgnoreWrite(offset, value, 4);
        }

        // Host-side configuration only.  UID0 stores wafer X/Y coordinates,
        // UID1 stores wafer number and the first three lot characters, and
        // UID2 stores the final four lot characters (RM0456 section 76.1).
        public void SetUID(uint word0, uint word1, uint word2)
        {
            WriteUInt32(UidOffset + 0x0, word0);
            WriteUInt32(UidOffset + 0x4, word1);
            WriteUInt32(UidOffset + 0x8, word2);
        }

        public long Size => InformationWindowSize;

        private void SetPartInformation(uint packageCode, uint flashSizeKiB)
        {
            if((packageCode & ~0x1FU) != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(packageCode));
            }
            if(flashSizeKiB > ushort.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(flashSizeKiB));
            }

            WriteUInt16(PackageOffset, (ushort)packageCode);
            WriteUInt16(FlashSizeOffset, (ushort)flashSizeKiB);
        }

        private void ResetUnspecifiedFactoryData()
        {
            // Temperature/VREF calibration values elsewhere in this aperture
            // are die-specific too. Keep them visibly unspecified instead of
            // manufacturing calibration constants that never came from ST.
            for(var index = 0; index < data.Length; index++)
            {
                data[index] = 0xFF;
            }
        }

        private bool IsValid(long offset, int width)
        {
            if(offset >= 0 && offset <= data.LongLength - width)
            {
                return true;
            }

            this.NoisyLog("Read outside device-information region: offset=0x{0:X}, width={1}",
                offset, width);
            return false;
        }

        private void IgnoreWrite(long offset, ulong value, int width)
        {
            this.NoisyLog(
                "Ignoring guest write to factory information: offset=0x{0:X}, width={1}, value=0x{2:X}",
                offset, width, value);
        }

        private void WriteUInt16(int offset, ushort value)
        {
            data[offset] = (byte)value;
            data[offset + 1] = (byte)(value >> 8);
        }

        private void WriteUInt32(int offset, uint value)
        {
            data[offset] = (byte)value;
            data[offset + 1] = (byte)(value >> 8);
            data[offset + 2] = (byte)(value >> 16);
            data[offset + 3] = (byte)(value >> 24);
        }

        private readonly byte[] data;

        // This peripheral is registered at 0x0BFA0400.  Offsets below are the
        // absolute RM0456 addresses translated into that local aperture.
        private const int InformationWindowSize = 0x400;
        private const int PackageOffset = 0x100;   // 0x0BFA0500
        private const int UidOffset = 0x300;       // 0x0BFA0700
        private const int FlashSizeOffset = 0x3A0; // 0x0BFA07A0

        // STM32U575RIT6Q: R = LQFP64, Q = internal SMPS; RM0456 encodes that
        // package as 0b01000. "I" denotes the 2-MiB density (0x800 KiB).
        private const uint Lqfp64SmpsPackageCode = 0x08;
        private const uint U575RiFlashSizeKiB = 0x0800;

        // Little-endian UID bytes spell an unmistakable synthetic lot string
        // "SIMU575". This identifies a simulator instance, never a real die.
        public const uint SimulationUidWord0 = 0x00000000;
        public const uint SimulationUidWord1 = 0x4D495300;
        public const uint SimulationUidWord2 = 0x35373555;
    }
}
