/*
    GNU linker script for the STMCAL STM32U575 MicroPython slot.
*/

MEMORY
{
    FLASH (rx)      : ORIGIN = 0x0C000000, LENGTH = 2048K
    FLASH_APP (rx)  : ORIGIN = 0x0C110000, LENGTH = 768K
    /* Flash block-device code classifies STM32U5 sectors via the 0x08000000 alias. */
    FLASH_FS (rx)   : ORIGIN = 0x081D0000, LENGTH = 192K
    RAM   (xrw)     : ORIGIN = 0x30000000, LENGTH = 768K
    SRAM4 (xrw)     : ORIGIN = 0x38000000, LENGTH = 16K
    FS_CACHE (xrw)  : ORIGIN = 0x38000000, LENGTH = 8K
}

_minimum_stack_size = 2K;
_minimum_heap_size = 16K;

_estack = ORIGIN(RAM) + LENGTH(RAM) - _estack_reserve;
_sstack = _estack - 16K;

_ram_start = ORIGIN(RAM);
_ram_end = ORIGIN(RAM) + LENGTH(RAM);
_heap_start = _ebss;
_heap_end = _sstack;

_micropy_hw_internal_flash_storage_ram_cache_start = ORIGIN(FS_CACHE);
_micropy_hw_internal_flash_storage_ram_cache_end = ORIGIN(FS_CACHE) + LENGTH(FS_CACHE);
_micropy_hw_internal_flash_storage_start = ORIGIN(FLASH_FS);
_micropy_hw_internal_flash_storage_end = ORIGIN(FLASH_FS) + LENGTH(FLASH_FS);
