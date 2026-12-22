#pragma once

#include "../Config.hpp"

namespace casioemu {
    class Emulator;

    class CPU {
        Emulator &emulator;

    private:
        template <typename value_type>
        struct Register {
            value_type raw;

            Register() {
                raw = 0;
            }
            operator value_type() {
                return raw;
            }
            Register<value_type> &operator=(value_type value) {
                raw = value;
                return *this;
            }
            Register<value_type> &operator&=(value_type value) {
                return *this = (value_type)(raw & value);
            }
            Register<value_type> &operator|=(value_type value) {
                return *this = (value_type)(raw | value);
            }
            Register<value_type> &operator^=(value_type value) {
                return *this = (value_type)(raw ^ value);
            }
            Register<value_type> &operator+=(value_type value) {
                return *this = (value_type)(raw + value);
            }
            Register<value_type> &operator-=(value_type value) {
                return *this = (value_type)(raw - value);
            }
        };

        typedef Register<uint8_t> reg8_t;
        typedef Register<uint16_t> reg16_t;

        uint8_t impl_last_dsr;
        uint8_t impl_flags_changed, impl_flags_out, impl_flags_in;
        uint8_t impl_shift_buffer;
        uint16_t impl_opcode, impl_long_imm;
        struct {
            uint32_t value, value_high;
            uint8_t register_index, register_size;
        } impl_operands[2];
        size_t impl_hint;
        uint16_t impl_csr_mask;

        bool real_hardware;

        void SetupOpcodeDispatch();
        void SetupRegisterProxies();

    public:
        CPU(Emulator &emulator);
        ~CPU();
        void SetupInternals();
        size_t GetCurrentRealPC();

        enum StatusFlag {
            PSW_C = 0x80,
            PSW_Z = 0x40,
            PSW_S = 0x20,
            PSW_OV = 0x10,
            PSW_MIE = 0x8,
            PSW_HC = 0x4,
            PSW_ELEVEL = 0x3
        };

        enum MemoryModel {
            MM_SMALL,
            MM_LARGE
        } memory_model;

        reg8_t reg_r[16], reg_cr[16];
        reg16_t reg_pc, reg_elr[4], &reg_lr;
        reg16_t reg_csr, reg_ecsr[4], &reg_lcsr;
        reg8_t reg_epsw[4], &reg_psw;
        reg16_t reg_sp, reg_ea;
        reg8_t reg_dsr;

        void SetMemoryModel(MemoryModel memory_model);
        void Next();
        void Reset();
        void Raise(size_t exception_level, size_t index);
        size_t GetExceptionLevel();
        bool GetMasterInterruptEnable();
        const char *GetBacktrace() const;
        uint8_t GetDSR() const;
        void SetDSR(uint8_t);

    private:
        struct StackFrame {
            bool lr_pushed;
            uint16_t lr_push_address, new_csr, new_pc;
        };

        struct FixedStack {
            StackFrame frames[32];
            uint8_t count;

            bool empty() const {
                return count == 0U;
            }
            StackFrame &back() {
                return frames[count - 1U];
            }
            void clear() {
                count = 0U;
            }
            void push_back(StackFrame frame) {
                if (count < (sizeof(frames) / sizeof(frames[0]))) {
                    frames[count++] = frame;
                }
            }
            void pop_back() {
                if (count != 0U) {
                    count--;
                }
            }
        } stack;

        uint16_t Fetch();

        enum OpcodeHint {
            H_IE = 0x0001,
            H_ST = 0x0002,
            H_DW = 0x0004,
            H_DS = 0x0008,
            H_IA = 0x0010,
            H_TI = 0x0020,
            H_WB = 0x0040
        };

        struct OpcodeSource {
            void (CPU::*handler_function)();
            size_t hint;
            uint16_t opcode;
            struct OperandMask {
                size_t register_size;
                uint16_t mask, shift;
            } operands[2];
        };
        static OpcodeSource opcode_sources[];
        OpcodeSource *opcode_dispatch[0x10000];
        OpcodeSource *LookupOpcode(uint16_t opcode);

        void OP_ADD();
        void OP_ADD16();
        void OP_ADDC();
        void OP_AND();
        void OP_MOV16();
        void OP_MOV();
        void OP_OR();
        void OP_XOR();
        void OP_CMP16();
        void OP_SUB();
        void OP_SUBC();
        void Add8();
        void ZSCheck();
        void ShiftLeft8();
        void ShiftRight8();
        void OP_SLL();
        void OP_SLLC();
        void OP_SRA();
        void OP_SRL();
        void OP_SRLC();
        void OP_LS_EA();
        void OP_LS_R();
        void OP_LS_I_R();
        void OP_LS_BP();
        void OP_LS_FP();
        void OP_LS_I();
        void LoadStore(uint16_t offset, size_t length);
        void OP_ADDSP();
        void OP_CTRL();
        void OP_PUSH();
        void OP_PUSHL();
        void OP_POP();
        void OP_POPL();
        void Push16(uint16_t data);
        uint16_t Pop16();
        void OP_CR_R();
        void OP_CR_EA();
        void BumpEA(size_t value_size);
        void OP_LEA();
        void OP_DAA();
        void OP_DAS();
        void OP_NEG();
        void OP_BITMOD();
        void OP_PSW_OR();
        void OP_PSW_AND();
        void OP_CPLC();
        void OP_BC();
        void OP_EXTBW();
        void OP_SWI();
        void OP_BRK();
        void OP_B();
        void OP_BL();
        void OP_MUL();
        void OP_DIV();
        void OP_INC_EA();
        void OP_DEC_EA();
        void OP_RT();
        void OP_RTI();
        void OP_NOP();
        void OP_DSR();
        uint16_t FetchFast();
    };
}
