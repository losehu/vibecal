    .syntax unified
    .section .rodata.fx991cnx_rom, "a", %progbits
    .global fx991cnx_rom_start
    .global fx991cnx_rom_tail_start
    .global fx991cnx_rom_end
    .global fx991cnx_rom_size
    .align 4
fx991cnx_rom_start:
    .incbin "fx991cnx/rom.bin", 0x0, 0x2beee
    .align 4
fx991cnx_rom_tail_start:
    .incbin "fx991cnx/rom.bin", 0x3ffc0, 0x40
fx991cnx_rom_end:
    .align 4
fx991cnx_rom_size = 0x40000
