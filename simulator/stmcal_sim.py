#!/usr/bin/env python3
"""Desktop shell for the STMCAL firmware layout.

The calculator skin and hit boxes are loaded from CasioEmuX.  The live backend
is Renode: the UI talks to the STMCAL.UIBridge peripheral for key input and LCD
frame capture from the running STM32U575RIT6Q model.
"""

from __future__ import annotations

import argparse
import binascii
import queue
import dataclasses
import os
import re
import struct
import subprocess
import sys
import threading
import time
import tkinter as tk
from pathlib import Path
from tkinter import ttk
from typing import Iterable

from PIL import Image, ImageTk

from renode_bridge import LCD_FRAMEBUFFER_SIZE, RenodeBackend, RenodeMonitorError


FLASH_PHYS_BASE = 0x08000000
FLASH_SECURE_BASE = 0x0C000000
FLASH_SIZE = 2 * 1024 * 1024
FLASH_SECURE_END = FLASH_SECURE_BASE + FLASH_SIZE

BOOTLOADER_PHYS = 0x08000000
BOOTLOADER_SECURE = 0x0C000000
BOOTLOADER_SIZE = 128 * 1024

FX991_PHYS = 0x08020000
FX991_SECURE = 0x0C020000
FX991_SIZE = 960 * 1024

MICROPYTHON_PHYS = 0x08110000
MICROPYTHON_SECURE = 0x0C110000
MICROPYTHON_SIZE = 768 * 1024

MICROPYTHON_FS_PHYS = 0x081D0000
MICROPYTHON_FS_SIZE = 192 * 1024

SRAM_START = 0x30000000
SRAM_END = 0x300C0000

DEFAULT_CASIOEMUX_ROOT = Path(
    os.environ.get("CASIOEMUX_ROOT", Path(__file__).resolve().parent.parent / "fx991cnx_emulator")
)
FX_KEY_SHIFT = 0x07
FX_KEY_MENU = 0x47
FX_KEY_ON = 0xFF
BOOTLOADER_PC_START = 0x0C000000
FX991_PC_START = 0x0C020000
MICROPYTHON_PC_START = 0x0C110000
MICROPYTHON_PC_END = 0x0C1D0000
DEFAULT_UI_SCALE = 1.0


@dataclasses.dataclass(frozen=True)
class SlotSpec:
    key: str
    title: str
    path: Path
    phys_addr: int
    secure_addr: int
    max_size: int


@dataclasses.dataclass
class FirmwareImage:
    spec: SlotSpec
    exists: bool = False
    size: int = 0
    msp: int | None = None
    reset: int | None = None
    crc32: int | None = None
    valid: bool = False
    error: str = "not loaded"
    data: bytes = b""

    @classmethod
    def load(cls, spec: SlotSpec) -> "FirmwareImage":
        image = cls(spec=spec)
        if not spec.path.exists():
            image.error = f"missing: {spec.path}"
            return image

        data = spec.path.read_bytes()
        image.exists = True
        image.size = len(data)
        image.data = data
        image.crc32 = binascii.crc32(data) & 0xFFFFFFFF

        if len(data) < 8:
            image.error = "too small for vector table"
            return image
        if len(data) > spec.max_size:
            image.error = f"too large: {len(data)} > {spec.max_size}"
            return image

        image.msp, image.reset = struct.unpack_from("<II", data, 0)
        if not (SRAM_START <= image.msp <= SRAM_END):
            image.error = f"bad MSP 0x{image.msp:08X}"
            return image
        if image.reset & 1 == 0:
            image.error = f"reset handler is not Thumb: 0x{image.reset:08X}"
            return image
        if not (spec.secure_addr <= image.reset < FLASH_SECURE_END):
            image.error = (
                f"reset 0x{image.reset:08X} outside slot "
                f"0x{spec.secure_addr:08X}..0x{FLASH_SECURE_END:08X}"
            )
            return image

        image.valid = True
        image.error = "ok"
        return image


@dataclasses.dataclass(frozen=True)
class Button:
    x: int
    y: int
    w: int
    h: int
    code: int
    key_name: str

    @property
    def display_name(self) -> str:
        return self.key_name or f"0x{self.code:02X}"


@dataclasses.dataclass(frozen=True)
class ModelInfo:
    model_name: str
    interface_image: Path
    interface_rect: tuple[int, int, int, int]
    buttons: tuple[Button, ...]
    screen_rect: tuple[int, int, int, int]
    status_sprites: tuple["StatusSprite", ...]
    ink: tuple[int, int, int]


@dataclasses.dataclass(frozen=True)
class StatusSprite:
    name: str
    src: tuple[int, int, int, int]
    dest: tuple[int, int, int, int]
    lcd_column: int


def _extract_model_string(text: str, key: str, default: str) -> str:
    match = re.search(rf"{re.escape(key)}\s*=\s*\"([^\"]+)\"", text)
    return match.group(1) if match else default


def _extract_model_tuple(text: str, key: str, default: tuple[int, ...]) -> tuple[int, ...]:
    match = re.search(rf"{re.escape(key)}\s*=\s*\{{([^}}]+)\}}", text)
    if not match:
        return default
    values = [int(token, 0) for token in re.findall(r"0x[0-9A-Fa-f]+|-?\d+", match.group(1))]
    return tuple(values) if values else default


def load_model(model_dir: Path) -> ModelInfo:
    model_lua = model_dir / "model.lua"
    text = model_lua.read_text(encoding="utf-8")

    model_name = _extract_model_string(text, "model_name", model_dir.name)
    image_name = _extract_model_string(text, "interface_image_path", "interface.png")
    rsd_interface = _extract_model_tuple(text, "rsd_interface", (0, 0, 0, 0, 0, 0))
    rsd_pixel = _extract_model_tuple(text, "rsd_pixel", (47, 112, 1, 1, 47, 112))
    ink = _extract_model_tuple(text, "ink_colour", (30, 52, 90))
    status_sprite_order = (
        ("rsd_s", 7),
        ("rsd_a", 15),
        ("rsd_m", 23),
        ("rsd_sto", 31),
        ("rsd_math", 47),
        ("rsd_d", 55),
        ("rsd_r", 63),
        ("rsd_g", 71),
        ("rsd_fix", 79),
        ("rsd_sci", 87),
        ("rsd_e", 95),
        ("rsd_cmplx", 103),
        ("rsd_angle", 111),
        ("rsd_wdown", 127),
        ("rsd_left", 135),
        ("rsd_down", 143),
        ("rsd_up", 151),
        ("rsd_right", 159),
        ("rsd_pause", 175),
        ("rsd_sun", 183),
    )

    status_sprites: list[StatusSprite] = []
    for key, lcd_column in status_sprite_order:
        sprite = _extract_model_tuple(text, key, ())
        if len(sprite) >= 6:
            src_x, src_y, width, height, dest_x, dest_y = sprite[:6]
            status_sprites.append(
                StatusSprite(
                    name=key,
                    src=(src_x, src_y, width, height),
                    dest=(dest_x, dest_y, width, height),
                    lcd_column=lcd_column,
                )
            )

    buttons: list[Button] = []
    generate_pattern = re.compile(
        r"generate\(\s*"
        r"(-?\d+)\s*,\s*(-?\d+)\s*,\s*(-?\d+)\s*,\s*(-?\d+)\s*,\s*"
        r"(-?\d+)\s*,\s*(-?\d+)\s*,\s*(-?\d+)\s*,\s*(-?\d+)\s*,\s*"
        r"\{(?P<body>.*?)\}\s*\)",
        re.S,
    )
    token_pattern = re.compile(r"(0x[0-9A-Fa-f]+|-?\d+)\s*,\s*'([^']*)'")

    for match in generate_pattern.finditer(text):
        px, py, w, h, nx, ny, sx, sy = [int(match.group(i)) for i in range(1, 9)]
        tokens = [(int(code, 0), key) for code, key in token_pattern.findall(match.group("body"))]
        cursor = 0
        for iy in range(ny):
            for ix in range(nx):
                if cursor >= len(tokens):
                    break
                code, key = tokens[cursor]
                buttons.append(Button(px + ix * sx, py + iy * sy, w, h, code, key))
                cursor += 1

    screen_x, screen_y = rsd_pixel[0], rsd_pixel[1]
    return ModelInfo(
        model_name=model_name,
        interface_image=model_dir / image_name,
        interface_rect=tuple(rsd_interface[:4]) if len(rsd_interface) >= 4 else (0, 0, 0, 0),
        buttons=tuple(buttons),
        screen_rect=(screen_x, screen_y, 192, 64),
        status_sprites=tuple(status_sprites),
        ink=(ink[0], ink[1], ink[2]),
    )


class StmcalSimulator:
    def __init__(self, root_dir: Path, casioemux_root: Path, scale: float, auto_renode: bool) -> None:
        self.root_dir = root_dir
        self.casioemux_root = casioemux_root
        self.scale = scale
        self.model_dir = self._find_model_dir()
        self.model = load_model(self.model_dir)
        self.renode: RenodeBackend | None = None
        self.renode_stop = threading.Event()
        self.renode_events: queue.Queue[tuple[str, object]] = queue.Queue()
        self.renode_power_cycles: queue.Queue[set[int]] = queue.Queue()
        self.renode_startup_codes: set[int] = set()
        self.renode_powered_off = False
        self.pressed_codes: set[int] = set()
        self.last_lcd_frame: bytes | None = None
        self.status_sprite_items: dict[str, int] = {}
        self.status_sprite_photos: dict[str, ImageTk.PhotoImage] = {}

        self.slots = {
            "bootloader": SlotSpec(
                "bootloader",
                "Bootloader",
                root_dir / "build/bootloader/stmcal_bootloader.bin",
                BOOTLOADER_PHYS,
                BOOTLOADER_SECURE,
                BOOTLOADER_SIZE,
            ),
            "fx991": SlotSpec(
                "fx991",
                "FX991 app",
                root_dir / "build/app/stmcal_app.bin",
                FX991_PHYS,
                FX991_SECURE,
                FX991_SIZE,
            ),
            "micropython": SlotSpec(
                "micropython",
                "MicroPython",
                root_dir / "build/micropython/firmware.bin",
                MICROPYTHON_PHYS,
                MICROPYTHON_SECURE,
                MICROPYTHON_SIZE,
            ),
        }
        self.images = {key: FirmwareImage.load(spec) for key, spec in self.slots.items()}

        self.window = tk.Tk()
        self.window.title("STMCAL STM32U575RIT6Q simulator")
        self.mode_var = tk.StringVar(value="powered off")
        self.boot_hold_var = tk.StringVar(value="none")
        self.last_key_var = tk.StringVar(value="-")
        self.status_var = tk.StringVar(value="")
        self._build_ui()
        self._set_status("ready")
        self._draw_screen("OFF", "Normal reset: FX991. Hold SHIFT: MicroPython. Hold MENU: bootloader.")
        self.window.after(50, self._drain_renode_events)
        if auto_renode:
            self.window.after(150, self.start_renode_backend)

    def _find_model_dir(self) -> Path:
        candidates = [
            self.casioemux_root / "models/fx991cnx",
            self.root_dir / "fx991cnx_emulator/models/fx991cnx",
            self.casioemux_root / "models/fx991cnx_emu",
        ]
        for candidate in candidates:
            if (candidate / "model.lua").exists() and (candidate / "interface.png").exists():
                return candidate
        raise FileNotFoundError("fx991cnx model.lua/interface.png not found")

    def _build_ui(self) -> None:
        main = ttk.Frame(self.window, padding=10)
        main.grid(row=0, column=0, sticky="nsew")
        self.window.columnconfigure(0, weight=1)
        self.window.rowconfigure(0, weight=1)

        self.interface_image = Image.open(self.model.interface_image).convert("RGBA")
        image = self._skin_image()
        self.skin_size = image.size
        scaled_size = (round(image.width * self.scale), round(image.height * self.scale))
        self.skin_photo = ImageTk.PhotoImage(image.resize(scaled_size, Image.Resampling.LANCZOS))

        self.canvas = tk.Canvas(main, width=scaled_size[0], height=scaled_size[1], highlightthickness=0)
        self.canvas.grid(row=0, column=0, sticky="n")
        self.canvas.create_image(0, 0, anchor="nw", image=self.skin_photo)
        self.canvas.bind("<ButtonPress-1>", self._on_canvas_press)
        self.canvas.bind("<ButtonRelease-1>", self._on_canvas_release)

        self._create_screen_items()

        side = ttk.Frame(main, padding=(12, 0, 0, 0))
        side.grid(row=0, column=1, sticky="nsew")

        ttk.Label(side, text=self.model.model_name, font=("", 15, "bold")).grid(row=0, column=0, sticky="w")
        ttk.Label(side, textvariable=self.mode_var).grid(row=1, column=0, sticky="w", pady=(0, 12))

        boot_box = ttk.LabelFrame(side, text="Boot keys", padding=8)
        boot_box.grid(row=2, column=0, sticky="ew", pady=(0, 10))
        for ix, (value, label) in enumerate(
            [("none", "Normal"), ("shift", "Hold SHIFT"), ("menu", "Hold MENU")]
        ):
            ttk.Radiobutton(boot_box, text=label, variable=self.boot_hold_var, value=value).grid(
                row=0, column=ix, padx=(0, 8), sticky="w"
            )

        controls = ttk.Frame(side)
        controls.grid(row=3, column=0, sticky="ew", pady=(0, 10))
        ttk.Button(controls, text="Restart STM32", command=self.reset).grid(row=0, column=0, sticky="ew", padx=(0, 6))
        self.renode_button = ttk.Button(controls, text="Start Renode", command=self.start_renode_backend)
        self.renode_button.grid(row=0, column=1, sticky="ew")
        self.renode_stop_button = ttk.Button(controls, text="Stop Renode", command=self.stop_renode_backend)
        self.renode_stop_button.grid(row=1, column=0, columnspan=2, sticky="ew", pady=(6, 0))

        slots_box = ttk.LabelFrame(side, text="Firmware slots", padding=8)
        slots_box.grid(row=4, column=0, sticky="ew", pady=(0, 10))
        for row, key in enumerate(["bootloader", "fx991", "micropython"]):
            ttk.Label(slots_box, text=self._format_image(self.images[key]), justify="left").grid(
                row=row, column=0, sticky="w", pady=(0, 6)
            )

        info_box = ttk.LabelFrame(side, text="Input", padding=8)
        info_box.grid(row=5, column=0, sticky="ew", pady=(0, 10))
        ttk.Label(info_box, text="Last key").grid(row=0, column=0, sticky="w")
        ttk.Label(info_box, textvariable=self.last_key_var).grid(row=0, column=1, sticky="w", padx=(8, 0))

        ttk.Label(side, textvariable=self.status_var, foreground="#555").grid(row=6, column=0, sticky="w")
        ttk.Button(side, text="Quit", command=self._quit).grid(row=7, column=0, sticky="ew", pady=(18, 0))

        self.window.bind("<KeyPress-s>", lambda _event: self.boot_hold_var.set("shift"))
        self.window.bind("<KeyPress-m>", lambda _event: self.boot_hold_var.set("menu"))
        self.window.bind("<KeyPress-n>", lambda _event: self.boot_hold_var.set("none"))
        self.window.bind("<Return>", lambda _event: self.reset())
        self.window.protocol("WM_DELETE_WINDOW", self._quit)

    def _skin_image(self) -> Image.Image:
        x, y, w, h = self.model.interface_rect
        if w <= 0 or h <= 0:
            return self.interface_image
        return self.interface_image.crop((x, y, x + w, y + h))

    def _create_screen_items(self) -> None:
        x, y, w, h = self._scaled_rect(self.model.screen_rect)
        self.screen_bg = self.canvas.create_rectangle(x, y, x + w, y + h, fill="#d5dcc9", outline="#75806d")
        self.screen_photo = ImageTk.PhotoImage(self._lcd_image(bytes(LCD_FRAMEBUFFER_SIZE)).resize(
            (round(w), round(h)),
            Image.Resampling.NEAREST,
        ))
        self.screen_bitmap = self.canvas.create_image(x, y, anchor="nw", image=self.screen_photo)
        self.screen_title = self.canvas.create_text(
            x + 8 * self.scale,
            y + 8 * self.scale,
            anchor="nw",
            text="",
            fill=self._rgb_hex(self.model.ink),
            font=("Menlo", max(10, round(12 * self.scale)), "bold"),
        )
        self.screen_body = self.canvas.create_text(
            x + 8 * self.scale,
            y + 26 * self.scale,
            anchor="nw",
            text="",
            width=w - 16 * self.scale,
            fill=self._rgb_hex(self.model.ink),
            font=("Menlo", max(9, round(10 * self.scale))),
        )
        self._create_status_sprite_items()

    def _create_status_sprite_items(self) -> None:
        for sprite in self.model.status_sprites:
            image = self._status_sprite_image(sprite)
            width = max(1, round(sprite.dest[2] * self.scale))
            height = max(1, round(sprite.dest[3] * self.scale))
            photo = ImageTk.PhotoImage(image.resize((width, height), Image.Resampling.NEAREST))
            x, y, _, _ = self._scaled_rect(sprite.dest)
            item = self.canvas.create_image(x, y, anchor="nw", image=photo, state="hidden")
            self.status_sprite_photos[sprite.name] = photo
            self.status_sprite_items[sprite.name] = item

    def _status_sprite_image(self, sprite: StatusSprite) -> Image.Image:
        sx, sy, width, height = sprite.src
        source = self.interface_image.crop((sx, sy, sx + width, sy + height)).convert("RGBA")
        alpha = source.getchannel("A")
        image = Image.new("RGBA", (width, height), (*self.model.ink, 0))
        image.putalpha(alpha)
        return image

    def _scaled_rect(self, rect: tuple[int, int, int, int]) -> tuple[int, int, int, int]:
        x, y, w, h = rect
        return (
            round(x * self.scale),
            round(y * self.scale),
            round(w * self.scale),
            round(h * self.scale),
        )

    @staticmethod
    def _rgb_hex(rgb: Iterable[int]) -> str:
        r, g, b = list(rgb)[:3]
        return f"#{r:02x}{g:02x}{b:02x}"

    def _format_image(self, image: FirmwareImage) -> str:
        title = f"{image.spec.title} @ 0x{image.spec.phys_addr:08X}"
        if not image.exists:
            return f"{title}\nmissing"
        verdict = "valid" if image.valid else f"invalid: {image.error}"
        reset = f"reset=0x{image.reset:08X}" if image.reset is not None else "reset=?"
        return f"{title}\n{verdict}, {image.size} bytes, {reset}, crc=0x{image.crc32:08X}"

    def _set_status(self, message: str) -> None:
        self.status_var.set(message)

    def _draw_screen(self, title: str, body: str) -> None:
        self._draw_lcd_frame(bytes(LCD_FRAMEBUFFER_SIZE), show_text=True)
        self.canvas.itemconfigure(self.screen_title, text=title[:24])
        self.canvas.itemconfigure(self.screen_body, text=body)

    def _draw_lcd_frame(self, frame: bytes, show_text: bool = False) -> None:
        x, y, w, h = self._scaled_rect(self.model.screen_rect)
        image = self._lcd_image(frame).resize((round(w), round(h)), Image.Resampling.NEAREST)
        self.screen_photo = ImageTk.PhotoImage(image)
        self.canvas.itemconfigure(self.screen_bitmap, image=self.screen_photo)
        self._draw_status_sprites(frame, show_text=show_text)
        text_state = "normal" if show_text else "hidden"
        self.canvas.itemconfigure(self.screen_title, state=text_state)
        self.canvas.itemconfigure(self.screen_body, state=text_state)

    def _draw_status_sprites(self, frame: bytes, show_text: bool = False) -> None:
        if show_text or len(frame) < LCD_FRAMEBUFFER_SIZE:
            for item in self.status_sprite_items.values():
                self.canvas.itemconfigure(item, state="hidden")
            return

        for sprite in self.model.status_sprites:
            item = self.status_sprite_items.get(sprite.name)
            if item is None:
                continue
            active = (frame[sprite.lcd_column] & 0x01) != 0
            self.canvas.itemconfigure(item, state="normal" if active else "hidden")

    def _lcd_image(self, frame: bytes) -> Image.Image:
        background = (213, 220, 201, 255)
        ink = (*self.model.ink, 255)
        image = Image.new("RGBA", (192, 64), background)
        pixels = image.load()
        if len(frame) < LCD_FRAMEBUFFER_SIZE:
            return image
        status_columns = {sprite.lcd_column for sprite in self.model.status_sprites}
        for page in range(8):
            page_offset = page * 192
            for x in range(192):
                value = frame[page_offset + x]
                if page == 0 and x in status_columns:
                    value &= 0xFE
                if value == 0:
                    continue
                base_y = page * 8
                for bit in range(8):
                    if (value & (1 << bit)) != 0:
                        pixels[x, base_y + bit] = ink
        return image

    def _on_canvas_press(self, event: tk.Event) -> None:
        x = int(event.x / self.scale)
        y = int(event.y / self.scale)
        button = self._button_at(x, y)
        if button is None:
            return
        self.last_key_var.set(f"{button.display_name} / code 0x{button.code:02X}")
        self.pressed_codes.add(button.code)
        self._highlight_button(button)
        if self.renode_powered_off and button.code == FX_KEY_SHIFT:
            self.boot_hold_var.set("shift")
            self._set_status("startup hold: SHIFT; press ON to boot MicroPython")
            return
        if self.renode_powered_off and button.code == FX_KEY_MENU:
            self.boot_hold_var.set("menu")
            self._set_status("startup hold: MENU; press ON to enter bootloader")
            return
        if button.code == FX_KEY_ON and self.renode_powered_off:
            self._request_power_cycle()
            return
        self._sync_keys_to_renode()

    def _on_canvas_release(self, _event: tk.Event) -> None:
        if hasattr(self, "button_highlight"):
            self.canvas.delete(self.button_highlight)
        self.pressed_codes.clear()
        self._sync_keys_to_renode()

    def _button_at(self, x: int, y: int) -> Button | None:
        for button in self.model.buttons:
            if button.x <= x < button.x + button.w and button.y <= y < button.y + button.h:
                return button
        return None

    def _highlight_button(self, button: Button) -> None:
        if hasattr(self, "button_highlight"):
            self.canvas.delete(self.button_highlight)
        x, y, w, h = self._scaled_rect((button.x, button.y, button.w, button.h))
        self.button_highlight = self.canvas.create_rectangle(
            x,
            y,
            x + w,
            y + h,
            outline="#2f80ed",
            width=max(2, round(2 * self.scale)),
        )

    def start_renode_backend(self, initial_pressed_codes: set[int] | None = None) -> None:
        if self.renode is not None and self.renode.running:
            self._set_status("Renode is already running")
            return
        if initial_pressed_codes is not None:
            self.renode_startup_codes = set(initial_pressed_codes)
        self.renode_button.configure(state="disabled")
        self.renode_stop.clear()
        self._set_status("starting Renode backend...")
        thread = threading.Thread(target=self._renode_worker, daemon=True)
        thread.start()

    def stop_renode_backend(self) -> None:
        self.renode_stop.set()
        backend = self.renode
        if backend is None:
            return
        self._set_status("stopping Renode backend...")
        threading.Thread(target=backend.stop, daemon=True).start()

    def _renode_worker(self) -> None:
        backend = RenodeBackend(self.root_dir)
        self.renode = backend
        try:
            startup_codes = set(self.renode_startup_codes)
            self.renode_startup_codes.clear()
            backend.start(startup_codes)
            self.renode_events.put(("status", "Renode live: bootloader -> FX991 app"))
            self.renode_events.put(("mode", "renode booting"))
            next_pc_poll = 0.0
            next_power_poll = 0.0
            next_lcd_poll = 0.0
            last_lcd_frame_count: int | None = None
            while not self.renode_stop.is_set():
                try:
                    startup_pressed = self.renode_power_cycles.get_nowait()
                except queue.Empty:
                    startup_pressed = None

                if startup_pressed is not None:
                    self.renode_events.put(("status", "restarting STM32U575..."))
                    backend.stop()
                    backend.start(startup_pressed)
                    self.last_lcd_frame = None
                    self.renode_powered_off = False
                    self.renode_events.put(("power", False))
                    self.renode_events.put(("mode", "renode booting"))
                    self.renode_events.put(("status", "Renode live after reset"))
                    next_pc_poll = 0.0
                    next_power_poll = 0.0
                    next_lcd_poll = 0.0
                    last_lcd_frame_count = None

                if not backend.running:
                    break

                backend.set_pressed_codes(set(self.pressed_codes))
                now = time.monotonic()
                if now >= next_pc_poll:
                    pc = backend.read_pc()
                    if pc is not None:
                        self.renode_events.put(("mode", self._mode_from_pc(pc)))
                    next_pc_poll = now + 1.0
                if now >= next_power_poll:
                    powered_off = backend.is_powered_off()
                    if powered_off != self.renode_powered_off:
                        self.renode_powered_off = powered_off
                        self.renode_events.put(("power", powered_off))
                    next_power_poll = now + 0.25
                if now >= next_lcd_poll:
                    frame_count = backend.read_lcd_frame_count()
                    if frame_count is None or frame_count != last_lcd_frame_count or self.last_lcd_frame is None:
                        frame = backend.read_lcd_framebuffer()
                        if frame is not None and frame != self.last_lcd_frame:
                            self.last_lcd_frame = frame
                            self.renode_events.put(("frame", frame))
                        last_lcd_frame_count = frame_count
                    next_lcd_poll = now + 0.04
                time.sleep(0.02)
        except (OSError, RenodeMonitorError, subprocess.SubprocessError) as exc:
            self.renode_events.put(("error", str(exc)))
        finally:
            backend.stop()
            self.renode_events.put(("stopped", "Renode stopped"))

    def _drain_renode_events(self) -> None:
        try:
            while True:
                kind, payload = self.renode_events.get_nowait()
                if kind == "frame":
                    self._draw_lcd_frame(payload if isinstance(payload, bytes) else bytes(LCD_FRAMEBUFFER_SIZE))
                elif kind == "status":
                    self._set_status(str(payload))
                    self.renode_button.configure(state="normal")
                elif kind == "mode":
                    if not self.renode_powered_off:
                        self.mode_var.set(str(payload))
                elif kind == "power":
                    if bool(payload):
                        self.mode_var.set("powered off")
                        self._set_status("power off: hold SHIFT/MENU, then press ON")
                    else:
                        self.mode_var.set("renode booting")
                elif kind == "error":
                    self._set_status(f"Renode error: {payload}")
                    self.renode_button.configure(state="normal")
                elif kind == "stopped":
                    if self.renode_stop.is_set():
                        self._set_status(str(payload))
                    self.renode_button.configure(state="normal")
        except queue.Empty:
            pass
        self.window.after(50, self._drain_renode_events)

    def _sync_keys_to_renode(self) -> None:
        backend = self.renode
        if backend is None or not backend.running:
            return
        if self.renode_powered_off:
            return
        pressed = set(self.pressed_codes)

        def send() -> None:
            try:
                backend.set_pressed_codes(pressed)
            except RenodeMonitorError as exc:
                self.renode_events.put(("error", str(exc)))

        threading.Thread(target=send, daemon=True).start()

    def _request_power_cycle(self) -> None:
        startup_pressed = set(self.pressed_codes) | self._boot_hold_codes()
        startup_pressed.add(FX_KEY_ON)
        self.renode_powered_off = False
        self.mode_var.set("renode booting")
        self._set_status("ON pressed: power cycling with startup keys")
        self.renode_power_cycles.put(startup_pressed)

    def _boot_hold_codes(self) -> set[int]:
        hold = self.boot_hold_var.get()
        if hold == "shift":
            return {FX_KEY_SHIFT}
        if hold == "menu":
            return {FX_KEY_MENU}
        return set()

    @staticmethod
    def _mode_from_pc(pc: int) -> str:
        if MICROPYTHON_PC_START <= pc < MICROPYTHON_PC_END:
            return "renode MicroPython"
        if FX991_PC_START <= pc < MICROPYTHON_PC_START:
            return "renode fx991 app"
        if BOOTLOADER_PC_START <= pc < FX991_PC_START:
            return "renode bootloader"
        return f"renode pc=0x{pc:08X}"

    def reset(self) -> None:
        backend = self.renode
        if backend is None or not backend.running:
            self.start_renode_backend(self._boot_hold_codes())
            return

        startup_pressed = self._boot_hold_codes()
        self.renode_powered_off = False
        self.mode_var.set("renode booting")
        self._set_status("restarting STM32U575 from reset vector...")
        self.renode_power_cycles.put(startup_pressed)

    def _quit(self) -> None:
        self.renode_stop.set()
        if self.renode is not None:
            self.renode.close()
        self.window.destroy()

    def run(self) -> None:
        self.window.mainloop()


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="STMCAL desktop simulator shell")
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parents[1])
    parser.add_argument("--casioemux-root", type=Path, default=DEFAULT_CASIOEMUX_ROOT)
    parser.add_argument("--scale", type=float, default=DEFAULT_UI_SCALE, help="UI scale; 1.0 keeps the LCD pixel-perfect")
    parser.add_argument("--no-renode", action="store_true", help="open the skin without starting Renode")
    return parser.parse_args(argv)


def main(argv: list[str]) -> int:
    args = parse_args(argv)
    app = StmcalSimulator(
        args.root.resolve(),
        args.casioemux_root.resolve(),
        args.scale,
        auto_renode=not args.no_renode,
    )
    app.run()
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
