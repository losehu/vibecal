#include "CPU.hpp"

#include "../Emulator.hpp"
#include "../Gui/ui.hpp"
#include "../Logger.hpp"
#include "Chipset.hpp"
#include "MMU.hpp"

#include <cstdint>

extern "C" {
extern const uint8_t fx991cnx_rom_start[];
extern const uint8_t fx991cnx_rom_tail_start[];
}

namespace casioemu {
    namespace {
        constexpr uint32_t kRomLogicalSize = 0x40000U;
        constexpr uint32_t kRomGapStart = 0x2BEEEU;
        constexpr uint32_t kRomGapEnd = 0x3FFC0U;

        __attribute__((always_inline)) inline uint8_t RomReadFast(uint32_t offset) {
            if (offset < kRomGapStart) {
                return fx991cnx_rom_start[offset];
            }
            if (offset < kRomGapEnd) {
                return 0xFFU;
            }
            if (offset < kRomLogicalSize) {
                return fx991cnx_rom_tail_start[offset - kRomGapEnd];
            }
            return 0U;
        }

        __attribute__((always_inline)) inline uint16_t RomRead16Fast(uint32_t offset) {
            return (uint16_t)(((uint16_t)RomReadFast(offset + 1U) << 8) | RomReadFast(offset));
        }
    }

    size_t CPU::GetCurrentRealPC() {
        return (reg_csr << 16) | reg_pc;
    }

    CPU::OpcodeSource CPU::opcode_sources[] = {
        //       function                hints            opcode    operand {size, mask, shift} x2
        // * Arithmetic Instructions
        {&CPU::OP_ADD        , H_WB                     , 0x8001, {{1, 0x000F,  8}, {1, 0x000F,  4}}},
        {&CPU::OP_ADD        , H_WB                     , 0x1000, {{1, 0x000F,  8}, {0, 0x00FF,  0}}},
        {&CPU::OP_ADD16      , H_WB                     , 0xF006, {{2, 0x000E,  8}, {2, 0x000E,  4}}},
        {&CPU::OP_ADD16      , H_WB               | H_IE, 0xE080, {{2, 0x000E,  8}, {0, 0x007F,  0}}},
        {&CPU::OP_ADDC       , H_WB                     , 0x8006, {{1, 0x000F,  8}, {1, 0x000F,  4}}},
        {&CPU::OP_ADDC       , H_WB                     , 0x6000, {{1, 0x000F,  8}, {0, 0x00FF,  0}}},
        {&CPU::OP_AND        , H_WB                     , 0x8002, {{1, 0x000F,  8}, {1, 0x000F,  4}}},
        {&CPU::OP_AND        , H_WB                     , 0x2000, {{1, 0x000F,  8}, {0, 0x00FF,  0}}},
        {&CPU::OP_SUB        ,                         0, 0x8007, {{1, 0x000F,  8}, {1, 0x000F,  4}}},
        {&CPU::OP_SUB        ,                         0, 0x7000, {{1, 0x000F,  8}, {0, 0x00FF,  0}}},
        {&CPU::OP_SUBC       ,                         0, 0x8005, {{1, 0x000F,  8}, {1, 0x000F,  4}}},
        {&CPU::OP_SUBC       ,                         0, 0x5000, {{1, 0x000F,  8}, {0, 0x00FF,  0}}},
        {&CPU::OP_MOV16      , H_WB                     , 0xF005, {{2, 0x000E,  8}, {2, 0x000E,  4}}},
        {&CPU::OP_MOV16      , H_WB               | H_IE, 0xE000, {{2, 0x000E,  8}, {0, 0x007F,  0}}},
        {&CPU::OP_MOV        , H_WB                     , 0x8000, {{1, 0x000F,  8}, {1, 0x000F,  4}}},
        {&CPU::OP_MOV        , H_WB                     , 0x0000, {{1, 0x000F,  8}, {0, 0x00FF,  0}}},
        {&CPU::OP_OR         , H_WB                     , 0x8003, {{1, 0x000F,  8}, {1, 0x000F,  4}}},
        {&CPU::OP_OR         , H_WB                     , 0x3000, {{1, 0x000F,  8}, {0, 0x00FF,  0}}},
        {&CPU::OP_XOR        , H_WB                     , 0x8004, {{1, 0x000F,  8}, {1, 0x000F,  4}}},
        {&CPU::OP_XOR        , H_WB                     , 0x4000, {{1, 0x000F,  8}, {0, 0x00FF,  0}}},
        {&CPU::OP_CMP16      ,                         0, 0xF007, {{2, 0x000E,  8}, {2, 0x000E,  4}}},
        {&CPU::OP_SUB        , H_WB                     , 0x8008, {{1, 0x000F,  8}, {1, 0x000F,  4}}},
        {&CPU::OP_SUBC       , H_WB                     , 0x8009, {{1, 0x000F,  8}, {1, 0x000F,  4}}},
        // * Shift Instructions
        {&CPU::OP_SLL        , H_WB                     , 0x800A, {{1, 0x000F,  8}, {1, 0x000F,  4}}},
        {&CPU::OP_SLL        , H_WB                     , 0x900A, {{1, 0x000F,  8}, {0, 0x0007,  4}}},
        {&CPU::OP_SLLC       , H_WB                     , 0x800B, {{1, 0x000F,  8}, {1, 0x000F,  4}}},
        {&CPU::OP_SLLC       , H_WB                     , 0x900B, {{1, 0x000F,  8}, {0, 0x0007,  4}}},
        {&CPU::OP_SRA        , H_WB                     , 0x800E, {{1, 0x000F,  8}, {1, 0x000F,  4}}},
        {&CPU::OP_SRA        , H_WB                     , 0x900E, {{1, 0x000F,  8}, {0, 0x0007,  4}}},
        {&CPU::OP_SRL        , H_WB                     , 0x800C, {{1, 0x000F,  8}, {1, 0x000F,  4}}},
        {&CPU::OP_SRL        , H_WB                     , 0x900C, {{1, 0x000F,  8}, {0, 0x0007,  4}}},
        {&CPU::OP_SRLC       , H_WB                     , 0x800D, {{1, 0x000F,  8}, {1, 0x000F,  4}}},
        {&CPU::OP_SRLC       , H_WB                     , 0x900D, {{1, 0x000F,  8}, {0, 0x0007,  4}}},
        // * Load/Store Instructions
        {&CPU::OP_LS_EA      , 2 << 8                   , 0x9032, {{0, 0x000E,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_EA      , 2 << 8 |      H_IA       , 0x9052, {{0, 0x000E,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_R       , 2 << 8                   , 0x9002, {{0, 0x000E,  8}, {2, 0x000E,  4}}},
        {&CPU::OP_LS_I_R     , 2 << 8 |      H_TI       , 0xA008, {{0, 0x000E,  8}, {2, 0x000E,  4}}},
        {&CPU::OP_LS_BP      , 2 << 8 |                0, 0xB000, {{0, 0x000E,  8}, {0, 0x003F,  0}}},
        {&CPU::OP_LS_FP      , 2 << 8 |                0, 0xB040, {{0, 0x000E,  8}, {0, 0x003F,  0}}},
        {&CPU::OP_LS_I       , 2 << 8 |      H_TI       , 0x9012, {{0, 0x000E,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_EA      , 1 << 8                   , 0x9030, {{0, 0x000F,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_EA      , 1 << 8 |      H_IA       , 0x9050, {{0, 0x000F,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_R       , 1 << 8                   , 0x9000, {{0, 0x000F,  8}, {2, 0x000E,  4}}},
        {&CPU::OP_LS_I_R     , 1 << 8 |      H_TI       , 0x9008, {{0, 0x000F,  8}, {2, 0x000E,  4}}},
        {&CPU::OP_LS_BP      , 1 << 8 |                0, 0xD000, {{0, 0x000F,  8}, {0, 0x003F,  0}}},
        {&CPU::OP_LS_FP      , 1 << 8 |                0, 0xD040, {{0, 0x000F,  8}, {0, 0x003F,  0}}},
        {&CPU::OP_LS_I       , 1 << 8 |      H_TI       , 0x9010, {{0, 0x000F,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_EA      , 4 << 8                   , 0x9034, {{0, 0x000C,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_EA      , 4 << 8 |      H_IA       , 0x9054, {{0, 0x000C,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_EA      , 8 << 8                   , 0x9036, {{0, 0x0008,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_EA      , 8 << 8 |      H_IA       , 0x9056, {{0, 0x0008,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_EA      , 2 << 8 |             H_ST, 0x9033, {{0, 0x000E,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_EA      , 2 << 8 |      H_IA | H_ST, 0x9053, {{0, 0x000E,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_R       , 2 << 8 |             H_ST, 0x9003, {{0, 0x000E,  8}, {2, 0x000E,  4}}},
        {&CPU::OP_LS_I_R     , 2 << 8 |      H_TI | H_ST, 0xA009, {{0, 0x000E,  8}, {2, 0x000E,  4}}},
        {&CPU::OP_LS_BP      , 2 << 8 |             H_ST, 0xB080, {{0, 0x000E,  8}, {0, 0x003F,  0}}},
        {&CPU::OP_LS_FP      , 2 << 8 |             H_ST, 0xB0C0, {{0, 0x000E,  8}, {0, 0x003F,  0}}},
        {&CPU::OP_LS_I       , 2 << 8 |      H_TI | H_ST, 0x9013, {{0, 0x000E,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_EA      , 1 << 8 |             H_ST, 0x9031, {{0, 0x000F,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_EA      , 1 << 8 |      H_IA | H_ST, 0x9051, {{0, 0x000F,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_R       , 1 << 8 |             H_ST, 0x9001, {{0, 0x000F,  8}, {2, 0x000E,  4}}},
        {&CPU::OP_LS_I_R     , 1 << 8 |      H_TI | H_ST, 0x9009, {{0, 0x000F,  8}, {2, 0x000E,  4}}},
        {&CPU::OP_LS_BP      , 1 << 8 |             H_ST, 0xD080, {{0, 0x000F,  8}, {0, 0x003F,  0}}},
        {&CPU::OP_LS_FP      , 1 << 8 |             H_ST, 0xD0C0, {{0, 0x000F,  8}, {0, 0x003F,  0}}},
        {&CPU::OP_LS_I       , 1 << 8 |      H_TI | H_ST, 0x9011, {{0, 0x000F,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_EA      , 4 << 8 |             H_ST, 0x9035, {{0, 0x000C,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_EA      , 4 << 8 |      H_IA | H_ST, 0x9055, {{0, 0x000C,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_EA      , 8 << 8 |             H_ST, 0x9037, {{0, 0x0008,  8}, {0,      0,  0}}},
        {&CPU::OP_LS_EA      , 8 << 8 |      H_IA | H_ST, 0x9057, {{0, 0x0008,  8}, {0,      0,  0}}},
        // * Control Register Access Instructions
        {&CPU::OP_ADDSP      ,                         0, 0xE100, {{0, 0x00FF,  0}, {0,      0,  0}}},
        {&CPU::OP_CTRL       ,                    1 << 8, 0xA00F, {{0,      0,  0}, {1, 0x000F,  4}}},
        {&CPU::OP_CTRL       ,                    2 << 8, 0xA00D, {{0,      0,  0}, {2, 0x000E,  8}}},
        {&CPU::OP_CTRL       ,                    3 << 8, 0xA00C, {{0,      0,  0}, {1, 0x000F,  4}}},
        {&CPU::OP_CTRL       , H_WB            |  4 << 8, 0xA005, {{2, 0x000E,  8}, {0,      0,  0}}},
        {&CPU::OP_CTRL       , H_WB            |  5 << 8, 0xA01A, {{2, 0x000E,  8}, {0,      0,  0}}},
        {&CPU::OP_CTRL       ,                    6 << 8, 0xA00B, {{0,      0,  0}, {1, 0x000F,  4}}},
        {&CPU::OP_CTRL       ,                    7 << 8, 0xE900, {{0,      0,  0}, {0, 0x00FF,  0}}},
        {&CPU::OP_CTRL       , H_WB            |  8 << 8, 0xA007, {{1, 0x000F,  8}, {0,      0,  0}}},
        {&CPU::OP_CTRL       , H_WB            |  9 << 8, 0xA004, {{1, 0x000F,  8}, {0,      0,  0}}},
        {&CPU::OP_CTRL       , H_WB            | 10 << 8, 0xA003, {{1, 0x000F,  8}, {0,      0,  0}}},
        {&CPU::OP_CTRL       ,                   11 << 8, 0xA10A, {{0,      0,  0}, {2, 0x000E,  4}}},
        // * PUSH/POP Instructions
        {&CPU::OP_PUSH       ,                         0, 0xF05E, {{0,      0,  0}, {2, 0x000E,  8}}},
        {&CPU::OP_PUSH       ,                         0, 0xF07E, {{0,      0,  0}, {8, 0x0008,  8}}},
        {&CPU::OP_PUSH       ,                         0, 0xF04E, {{0,      0,  0}, {1, 0x000F,  8}}},
        {&CPU::OP_PUSH       ,                         0, 0xF06E, {{0,      0,  0}, {4, 0x000C,  8}}},
        {&CPU::OP_PUSHL      ,                         0, 0xF0CE, {{0,      0,  0}, {0, 0x000F,  8}}},
        {&CPU::OP_POP        , H_WB                     , 0xF01E, {{2, 0x000E,  8}, {0,      0,  0}}},
        {&CPU::OP_POP        , H_WB                     , 0xF03E, {{8, 0x0008,  8}, {0,      0,  0}}},
        {&CPU::OP_POP        , H_WB                     , 0xF00E, {{1, 0x000F,  8}, {0,      0,  0}}},
        {&CPU::OP_POP        , H_WB                     , 0xF02E, {{4, 0x000C,  8}, {0,      0,  0}}},
        {&CPU::OP_POPL       ,                         0, 0xF08E, {{0, 0x000F,  8}, {0,      0,  0}}},
        // * Coprocessor Data Transfer Instructions
        {&CPU::OP_CR_R       ,                         0, 0xA00E, {{0, 0x000F,  8}, {0, 0x000F,  4}}},
        {&CPU::OP_CR_EA      ,      2 << 8 |           0, 0xF02D, {{0,      0,  0}, {0, 0x000E,  8}}},
        {&CPU::OP_CR_EA      ,      2 << 8 | H_IA       , 0xF03D, {{0,      0,  0}, {0, 0x000E,  8}}},
        {&CPU::OP_CR_EA      ,      1 << 8 |           0, 0xF00D, {{0,      0,  0}, {0, 0x000F,  8}}},
        {&CPU::OP_CR_EA      ,      1 << 8 | H_IA       , 0xF01D, {{0,      0,  0}, {0, 0x000F,  8}}},
        {&CPU::OP_CR_EA      ,      4 << 8 |           0, 0xF04D, {{0,      0,  0}, {0, 0x000C,  8}}},
        {&CPU::OP_CR_EA      ,      4 << 8 | H_IA       , 0xF05D, {{0,      0,  0}, {0, 0x000C,  8}}},
        {&CPU::OP_CR_EA      ,      8 << 8 |           0, 0xF06D, {{0,      0,  0}, {0, 0x0008,  8}}},
        {&CPU::OP_CR_EA      ,      8 << 8 | H_IA       , 0xF07D, {{0,      0,  0}, {0, 0x0008,  8}}},
        {&CPU::OP_CR_R       ,                      H_ST, 0xA006, {{0, 0x000F,  8}, {0, 0x000F,  4}}},
        {&CPU::OP_CR_EA      ,      2 << 8 |        H_ST, 0xF0AD, {{0, 0x000E,  8}, {0,      0,  0}}},
        {&CPU::OP_CR_EA      ,      2 << 8 | H_IA | H_ST, 0xF0BD, {{0, 0x000E,  8}, {0,      0,  0}}},
        {&CPU::OP_CR_EA      ,      1 << 8 |        H_ST, 0xF08D, {{0, 0x000F,  8}, {0,      0,  0}}},
        {&CPU::OP_CR_EA      ,      1 << 8 | H_IA | H_ST, 0xF09D, {{0, 0x000F,  8}, {0,      0,  0}}},
        {&CPU::OP_CR_EA      ,      4 << 8 |        H_ST, 0xF0CD, {{0, 0x000C,  8}, {0,      0,  0}}},
        {&CPU::OP_CR_EA      ,      4 << 8 | H_IA | H_ST, 0xF0DD, {{0, 0x000C,  8}, {0,      0,  0}}},
        {&CPU::OP_CR_EA      ,      8 << 8 |        H_ST, 0xF0ED, {{0, 0x0008,  8}, {0,      0,  0}}},
        {&CPU::OP_CR_EA      ,      8 << 8 | H_IA | H_ST, 0xF0FD, {{0, 0x0008,  8}, {0,      0,  0}}},
        // * EA Register Data Transfer Instructions
        {&CPU::OP_LEA        ,                         0, 0xF00A, {{0,      0,  0}, {2, 0x000E,  4}}},
        {&CPU::OP_LEA        ,        H_TI              , 0xF00B, {{0,      0,  0}, {2, 0x000E,  4}}},
        {&CPU::OP_LEA        ,        H_TI              , 0xF00C, {{0,      0,  0}, {0,      0,  0}}},
        // * ALU Instructions
        {&CPU::OP_DAA        , H_WB                     , 0x801F, {{1, 0x000F,  8}, {0,      0,  0}}},
        {&CPU::OP_DAS        , H_WB                     , 0x803F, {{1, 0x000F,  8}, {0,      0,  0}}},
        {&CPU::OP_NEG        , H_WB                     , 0x805F, {{1, 0x000F,  8}, {0,      0,  0}}},
        // * Bit Access Instructions
        {&CPU::OP_BITMOD     ,                         0, 0xA000, {{0, 0x000F,  8}, {0, 0x0007,  4}}},
        {&CPU::OP_BITMOD     ,        H_TI              , 0xA080, {{0,      0,  0}, {0, 0x0007,  4}}},
        {&CPU::OP_BITMOD     ,                         0, 0xA002, {{0, 0x000F,  8}, {0, 0x0007,  4}}},
        {&CPU::OP_BITMOD     ,        H_TI              , 0xA082, {{0,      0,  0}, {0, 0x0007,  4}}},
        {&CPU::OP_BITMOD     ,                         0, 0xA001, {{0, 0x000F,  8}, {0, 0x0007,  4}}},
        {&CPU::OP_BITMOD     ,        H_TI              , 0xA081, {{0,      0,  0}, {0, 0x0007,  4}}},
        // * PSW Access Instructions
        {&CPU::OP_PSW_OR     ,                         0, 0xED08, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_PSW_AND    ,                         0, 0xEBF7, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_PSW_OR     ,                         0, 0xED80, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_PSW_AND    ,                         0, 0xEB7F, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_CPLC       ,                         0, 0xFECF, {{0,      0,  0}, {0,      0,  0}}},
        // * Conditional Relative Branch Instructions
        {&CPU::OP_BC         ,                         0, 0xC000, {{0, 0x00FF,  0}, {0,      0,  0}}},
        {&CPU::OP_BC         ,                         0, 0xC100, {{0, 0x00FF,  0}, {0,      0,  0}}},
        {&CPU::OP_BC         ,                         0, 0xC200, {{0, 0x00FF,  0}, {0,      0,  0}}},
        {&CPU::OP_BC         ,                         0, 0xC300, {{0, 0x00FF,  0}, {0,      0,  0}}},
        {&CPU::OP_BC         ,                         0, 0xC400, {{0, 0x00FF,  0}, {0,      0,  0}}},
        {&CPU::OP_BC         ,                         0, 0xC500, {{0, 0x00FF,  0}, {0,      0,  0}}},
        {&CPU::OP_BC         ,                         0, 0xC600, {{0, 0x00FF,  0}, {0,      0,  0}}},
        {&CPU::OP_BC         ,                         0, 0xC700, {{0, 0x00FF,  0}, {0,      0,  0}}},
        {&CPU::OP_BC         ,                         0, 0xC800, {{0, 0x00FF,  0}, {0,      0,  0}}},
        {&CPU::OP_BC         ,                         0, 0xC900, {{0, 0x00FF,  0}, {0,      0,  0}}},
        {&CPU::OP_BC         ,                         0, 0xCA00, {{0, 0x00FF,  0}, {0,      0,  0}}},
        {&CPU::OP_BC         ,                         0, 0xCB00, {{0, 0x00FF,  0}, {0,      0,  0}}},
        {&CPU::OP_BC         ,                         0, 0xCC00, {{0, 0x00FF,  0}, {0,      0,  0}}},
        {&CPU::OP_BC         ,                         0, 0xCD00, {{0, 0x00FF,  0}, {0,      0,  0}}},
        {&CPU::OP_BC         ,                         0, 0xCE00, {{0, 0x00FF,  0}, {0,      0,  0}}},
        // * Sign Extension Instruction
        {&CPU::OP_EXTBW      ,                         0, 0x810F, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_EXTBW      ,                         0, 0x832F, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_EXTBW      ,                         0, 0x854F, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_EXTBW      ,                         0, 0x876F, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_EXTBW      ,                         0, 0x898F, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_EXTBW      ,                         0, 0x8BAF, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_EXTBW      ,                         0, 0x8DCF, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_EXTBW      ,                         0, 0x8FEF, {{0,      0,  0}, {0,      0,  0}}},
        // * Software Interrupt Instructions
        {&CPU::OP_SWI        ,                         0, 0xE500, {{0, 0x003F,  0}, {0,      0,  0}}},
        {&CPU::OP_BRK        ,                         0, 0xFFFF, {{0,      0,  0}, {0,      0,  0}}},
        // * Branch Instructions
        {&CPU::OP_B          ,        H_TI              , 0xF000, {{0,      0,  0}, {0, 0x000F,  8}}},
        {&CPU::OP_B          ,                         0, 0xF002, {{0,      0,  0}, {2, 0x000E,  4}}},
        {&CPU::OP_BL         ,        H_TI              , 0xF001, {{0,      0,  0}, {0, 0x000F,  8}}},
        {&CPU::OP_BL         ,                         0, 0xF003, {{0,      0,  0}, {2, 0x000E,  4}}},
        // * Multiplication and Division Instructions
        {&CPU::OP_MUL        , H_WB                     , 0xF004, {{2, 0x000E,  8}, {1, 0x000F,  4}}},
        {&CPU::OP_DIV        , H_WB                     , 0xF009, {{2, 0x000E,  8}, {1, 0x000F,  4}}},
        // * Miscellaneous Instructions
        {&CPU::OP_INC_EA     ,                         0, 0xFE2F, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_DEC_EA     ,                         0, 0xFE3F, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_RT         ,                         0, 0xFE1F, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_RTI        ,                         0, 0xFE0F, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_NOP        ,                         0, 0xFE8F, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_DSR        ,               H_DS       , 0xFE9F, {{0,      0,  0}, {0,      0,  0}}},
        {&CPU::OP_DSR        ,               H_DS | H_DW, 0xE300, {{0, 0x00FF,  0}, {0,      0,  0}}},
        {&CPU::OP_DSR        ,               H_DS | H_DW, 0x900F, {{1, 0x000F,  4}, {0,      0,  0}}}};

    void CPU::OP_NOP() {
    }

    void CPU::OP_DSR() {
        if (impl_hint & H_DW)
            impl_last_dsr = impl_operands[0].value;
        reg_dsr = impl_last_dsr;
    }

    CPU::CPU(Emulator &_emulator) : emulator(_emulator), reg_lr(reg_elr[0]), reg_lcsr(reg_ecsr[0]), reg_psw(reg_epsw[0]) {
        stack.clear();
    }

    CPU::~CPU() {
    }

    void CPU::SetupInternals() {
        SetupOpcodeDispatch();
        SetupRegisterProxies();
        impl_csr_mask = (uint16_t)emulator.GetModelInfo("csr_mask");
        real_hardware = emulator.GetModelInfo("real_hardware") != 0;
    }

    void CPU::SetupOpcodeDispatch() {
        for (size_t ix = 0U; ix < (sizeof(opcode_dispatch) / sizeof(opcode_dispatch[0])); ix++) {
            opcode_dispatch[ix] = nullptr;
        }

        for (size_t ix = 0U; ix < (sizeof(opcode_sources) / sizeof(opcode_sources[0])); ix++) {
            OpcodeSource &handler = opcode_sources[ix];
            uint32_t varying_bits = 0U;

            for (size_t ox = 0U; ox < 2U; ox++) {
                varying_bits |= ((uint32_t)handler.operands[ox].mask << handler.operands[ox].shift);
            }

            uint32_t variant = varying_bits;
            while (true) {
                uint32_t opcode = (uint32_t)handler.opcode | variant;
                if (opcode_dispatch[opcode] != nullptr) {
                    PANIC("clashing opcode");
                }
                opcode_dispatch[opcode] = &handler;

                if (variant == 0U) {
                    break;
                }
                variant = (variant - 1U) & varying_bits;
            }
        }
    }

    void CPU::SetupRegisterProxies() {
    }

    CPU::OpcodeSource *CPU::LookupOpcode(uint16_t opcode) {
        return opcode_dispatch[opcode];
    }

    uint16_t CPU::Fetch() {
        if (reg_csr.raw & ~impl_csr_mask) {
            logger::Info("warning: CSR masked bits set: %04zX\n", reg_csr.raw);
            reg_csr.raw &= impl_csr_mask;
        }
        if (reg_pc.raw & 1) {
            logger::Info("warning: PC LSB set: %04zX\n", reg_pc.raw);
            reg_pc.raw &= ~1;
        }
        uint16_t opcode = emulator.chipset.mmu.ReadCode((reg_csr.raw << 16) | reg_pc.raw);
        reg_pc.raw = (uint16_t)(reg_pc.raw + 2);
        return opcode;
    }

    __attribute__((always_inline)) inline uint16_t CPU::FetchFast() {
        uint32_t address = (((uint32_t)reg_csr.raw) << 16) | reg_pc.raw;
        uint32_t rom_offset = address & ~1U;

        reg_pc.raw = (uint16_t)(reg_pc.raw + 2);

        if (rom_offset < 0x40000U) {
            return RomRead16Fast(rom_offset);
        }

        rom_offset = (address - 0x50000U) & ~1U;
        if (rom_offset < 0x10000U) {
            return RomRead16Fast(rom_offset);
        }

        return emulator.chipset.mmu.ReadCode(address);
    }

    void CPU::Next() {
        /**
         * `reg_dsr` only affects the current instruction. The old DSR is stored in
         * `impl_last_dsr` and is recalled every time a DSR instruction is encountered
         * that activates DSR addressing without actually changing DSR.
         */
        reg_dsr = 0;

        while (1) {
            impl_opcode = FetchFast();
            OpcodeSource *handler = LookupOpcode(impl_opcode);

            if (!handler) {
                logger::Info("unrecognized instruction %04X at %06zX\n", impl_opcode, (((size_t)reg_csr.raw) << 16) | (reg_pc.raw - 2));
                continue;
            }

            impl_long_imm = 0;
            if (handler->hint & H_TI)
                impl_long_imm = FetchFast();

            for (size_t ix = 0; ix != sizeof(impl_operands) / sizeof(impl_operands[0]); ++ix) {
                impl_operands[ix].value = (impl_opcode >> handler->operands[ix].shift) & handler->operands[ix].mask;
                impl_operands[ix].value_high = 0;
                impl_operands[ix].register_index = impl_operands[ix].value;
                impl_operands[ix].register_size = handler->operands[ix].register_size;

                if (impl_operands[ix].register_size) {
                    uint8_t reg = impl_operands[ix].register_index;
                    switch (impl_operands[ix].register_size) {
                    case 1:
                        impl_operands[ix].value = reg_r[reg].raw;
                        break;
                    case 2:
                        impl_operands[ix].value = (uint32_t)reg_r[reg].raw |
                                                  ((uint32_t)reg_r[reg + 1U].raw << 8);
                        break;
                    case 4:
                        impl_operands[ix].value = (uint32_t)reg_r[reg].raw |
                                                  ((uint32_t)reg_r[reg + 1U].raw << 8) |
                                                  ((uint32_t)reg_r[reg + 2U].raw << 16) |
                                                  ((uint32_t)reg_r[reg + 3U].raw << 24);
                        break;
                    case 8:
                        impl_operands[ix].value = (uint32_t)reg_r[reg].raw |
                                                  ((uint32_t)reg_r[reg + 1U].raw << 8) |
                                                  ((uint32_t)reg_r[reg + 2U].raw << 16) |
                                                  ((uint32_t)reg_r[reg + 3U].raw << 24);
                        impl_operands[ix].value_high = (uint32_t)reg_r[reg + 4U].raw |
                                                       ((uint32_t)reg_r[reg + 5U].raw << 8) |
                                                       ((uint32_t)reg_r[reg + 6U].raw << 16) |
                                                       ((uint32_t)reg_r[reg + 7U].raw << 24);
                        break;
                    default:
                        impl_operands[ix].value = 0;
                        break;
                    }
                }
            }
            impl_hint = handler->hint;

            impl_flags_changed = 0;
            impl_flags_in = reg_psw;
            /**
             * Yes, Z is always set to 1. While `impl_flags_changed` may not have
             * PSW_Z set, `impl_flags_out` does as most of the time Z is calculated
             * by one or more calls to `ZSCheck`. `ZSCheck` only changes Z if the
             * value it checks is non-zero, otherwise it leaves it alone.
             */
            impl_flags_out = PSW_Z;
            (this->*(handler->handler_function))();
            reg_psw &= ~impl_flags_changed;
            reg_psw |= impl_flags_out & impl_flags_changed;

            if (handler->hint & H_WB && impl_operands[0].register_size) {
                uint8_t reg = impl_operands[0].register_index;
                switch (impl_operands[0].register_size) {
                case 1:
                    reg_r[reg].raw = (uint8_t)impl_operands[0].value;
                    break;
                case 2:
                    reg_r[reg].raw = (uint8_t)impl_operands[0].value;
                    reg_r[reg + 1U].raw = (uint8_t)(impl_operands[0].value >> 8);
                    break;
                case 4:
                    reg_r[reg].raw = (uint8_t)impl_operands[0].value;
                    reg_r[reg + 1U].raw = (uint8_t)(impl_operands[0].value >> 8);
                    reg_r[reg + 2U].raw = (uint8_t)(impl_operands[0].value >> 16);
                    reg_r[reg + 3U].raw = (uint8_t)(impl_operands[0].value >> 24);
                    break;
                case 8:
                    reg_r[reg].raw = (uint8_t)impl_operands[0].value;
                    reg_r[reg + 1U].raw = (uint8_t)(impl_operands[0].value >> 8);
                    reg_r[reg + 2U].raw = (uint8_t)(impl_operands[0].value >> 16);
                    reg_r[reg + 3U].raw = (uint8_t)(impl_operands[0].value >> 24);
                    reg_r[reg + 4U].raw = (uint8_t)impl_operands[0].value_high;
                    reg_r[reg + 5U].raw = (uint8_t)(impl_operands[0].value_high >> 8);
                    reg_r[reg + 6U].raw = (uint8_t)(impl_operands[0].value_high >> 16);
                    reg_r[reg + 7U].raw = (uint8_t)(impl_operands[0].value_high >> 24);
                    break;
                default:
                    break;
                }
            }

            // It's impossible to pause right after a DSR prefix instruction, which can result in something like this:
            // [ o ] DSR<-...
            // [ > ] ... <--- this line is not highlighted
            // [ o ] ... <--- this line is highlighted instead
            if (code_viewer) {
                if ((code_viewer->debug_flags & DEBUG_BREAKPOINT) && code_viewer->TryTrigBP(reg_csr, reg_pc)) {
                    emulator.SetPaused(true);
                } else if ((code_viewer->debug_flags & DEBUG_STEP) && code_viewer->TryTrigBP(reg_csr, reg_pc, false)) {
                    emulator.SetPaused(true);
                }
            }

            if (!(handler->hint & H_DS))
                break;
        }
    }

    void CPU::SetMemoryModel(MemoryModel _memory_model) {
        memory_model = _memory_model;
    }

    void CPU::Reset() {
        reg_sp = emulator.chipset.mmu.ReadCode(0);
        reg_dsr = 0;
        reg_psw = 0;
        stack.clear();
    }

    void CPU::Raise(size_t exception_level, size_t index) {
        reg_elr[exception_level].raw = reg_pc.raw;
        reg_ecsr[exception_level].raw = reg_csr.raw;
        reg_epsw[exception_level].raw = reg_psw.raw;
        if (exception_level == 1) reg_psw.raw &= ~PSW_MIE;
        reg_psw.raw = (reg_psw.raw & ~PSW_ELEVEL) | exception_level;
        reg_csr.raw = 0;
        reg_pc.raw = emulator.chipset.mmu.ReadCode(index * 2);
    }

    size_t CPU::GetExceptionLevel() {
        return reg_psw.raw & PSW_ELEVEL;
    }

    bool CPU::GetMasterInterruptEnable() {
        return reg_psw & PSW_MIE;
    }

    const char *CPU::GetBacktrace() const {
        return "";
    }

    uint8_t CPU::GetDSR() const {
        return impl_last_dsr;
    }

    void CPU::SetDSR(uint8_t dsr) {
        impl_last_dsr = dsr;
    }
} // namespace casioemu
