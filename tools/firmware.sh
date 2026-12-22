#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_DIR="${ROOT}/build"
CUBE_GCC="/Applications/STM32CubeIDE.app/Contents/Eclipse/plugins/com.st.stm32cube.ide.mcu.externaltools.gnu-tools-for-stm32.14.3.rel1.macosaarch64_1.0.0.202602081740/tools/bin"
CUBE_OPENOCD="/Applications/STM32CubeIDE.app/Contents/Eclipse/plugins/com.st.stm32cube.ide.mcu.externaltools.openocd.macosaarch64_1.0.0.202601242230/tools/bin/openocd"
CUBE_OPENOCD_SCRIPTS="/Applications/STM32CubeIDE.app/Contents/Eclipse/plugins/com.st.stm32cube.ide.mcu.debug.openocd_2.3.300.202602021527/resources/openocd/st_scripts"
MAKE_JOBS="${MAKE_JOBS:-$(sysctl -n hw.ncpu 2>/dev/null || getconf _NPROCESSORS_ONLN 2>/dev/null || printf '4')}"
STLINK_FREQ="${STLINK_FREQ:-48000}"
STLINK_VERIFY="${STLINK_VERIFY:-1}"

usage() {
  cat <<'EOF'
Usage:
  tools/firmware.sh build-bootloader
  tools/firmware.sh build-app
  tools/firmware.sh build-micropython
  tools/firmware.sh build-all
  tools/firmware.sh stlink-bootloader
  tools/firmware.sh stlink-app
  tools/firmware.sh stlink-micropython
  tools/firmware.sh serial-app [serial-port] [address]
  tools/firmware.sh serial-app [address]
  tools/firmware.sh serial-micropython [serial-port]
  tools/firmware.sh mpy-file <script.py> [serial-port]
  tools/firmware.sh ble-micropython
  tools/firmware.sh ble-mpy-file <script.py>
  tools/firmware.sh ble-app [address]
  tools/firmware.sh clean

Outputs:
  build/bootloader/stmcal_bootloader.elf
  build/bootloader/stmcal_bootloader.bin
  build/app/stmcal_app.elf
  build/app/stmcal_app.bin
  build/micropython/firmware.elf
  build/micropython/firmware.bin
EOF
}

looks_like_address() {
  [[ "$1" =~ ^(0x[0-9a-fA-F]+|[0-9]+)$ ]]
}

toolchain_bin() {
  if [[ -x "${CUBE_GCC}/arm-none-eabi-gcc" ]]; then
    printf '%s\n' "${CUBE_GCC}"
    return
  fi

  local gcc_path
  gcc_path="$(command -v arm-none-eabi-gcc || true)"
  if [[ -n "${gcc_path}" ]]; then
    printf '%s\n' "$(dirname "${gcc_path}")"
    return
  fi

  echo "arm-none-eabi-gcc not found" >&2
  exit 1
}

programmer_cli() {
  local cli
  cli="$(command -v STM32_Programmer_CLI || true)"
  if [[ -n "${cli}" ]]; then
    printf '%s\n' "${cli}"
    return
  fi

  for candidate in \
    "/Applications/STM32CubeIDE.app/Contents/Eclipse/plugins/com.st.stm32cube.ide.mcu.externaltools.cubeprogrammer.macosaarch64_1.0.0.202601242230/tools/bin/STM32_Programmer_CLI" \
    "/Applications/STMicroelectronics/STM32Cube/STM32CubeProgrammer/STM32CubeProgrammer.app/Contents/MacOs/bin/STM32_Programmer_CLI" \
    "/Applications/STMicroelectronics/STM32Cube/STM32CubeProgrammer/bin/STM32_Programmer_CLI"
  do
    if [[ -x "${candidate}" ]]; then
      printf '%s\n' "${candidate}"
      return
    fi
  done

  echo "STM32_Programmer_CLI not found" >&2
  return 1
}

flash_with_programmer_cli() {
  local image="$1"
  local address="$2"
  local cli
  local verify_args=()

  cli="$(programmer_cli)"
  if [[ "${STLINK_VERIFY}" != "0" ]]; then
    verify_args=(-v)
  fi

  "${cli}" \
    --connect port=SWD freq="${STLINK_FREQ}" mode=UR reset=HWrst LPM \
    --download "${image}" "${address}" \
    "${verify_args[@]}" \
    -hardRst
}

openocd_bin() {
  local openocd_path
  openocd_path="$(command -v openocd || true)"
  if [[ -n "${openocd_path}" ]]; then
    printf '%s\n' "${openocd_path}"
    return
  fi

  if [[ -x "${CUBE_OPENOCD}" ]]; then
    printf '%s\n' "${CUBE_OPENOCD}"
    return
  fi

  echo "openocd not found" >&2
  return 1
}

openocd_scripts() {
  local openocd_path="$1"
  local prefix

  prefix="$(cd "$(dirname "${openocd_path}")/.." && pwd)"
  for candidate in \
    "${prefix}/share/openocd/scripts" \
    "/opt/homebrew/share/openocd/scripts" \
    "/usr/local/share/openocd/scripts" \
    "${CUBE_OPENOCD_SCRIPTS}"
  do
    if [[ -d "${candidate}" ]]; then
      printf '%s\n' "${candidate}"
      return
    fi
  done

  echo "OpenOCD scripts directory not found" >&2
  return 1
}

flash_with_openocd() {
  local image="$1"
  local openocd_path
  local scripts_path
  local verify_cmd

  openocd_path="$(openocd_bin)"
  scripts_path="$(openocd_scripts "${openocd_path}")"
  verify_cmd=""
  if [[ "${STLINK_VERIFY}" != "0" ]]; then
    verify_cmd=" verify"
  fi

  "${openocd_path}" \
    -s "${scripts_path}" \
    -f interface/stlink.cfg \
    -f target/stm32u5x.cfg \
    -c "reset_config srst_nogate connect_assert_srst" \
    -c "adapter speed ${STLINK_FREQ}" \
    -c "init; reset init; program ${image}${verify_cmd} reset exit"
}

flash_bin_with_openocd() {
  local image="$1"
  local address="$2"
  local openocd_path
  local scripts_path
  local verify_cmd

  openocd_path="$(openocd_bin)"
  scripts_path="$(openocd_scripts "${openocd_path}")"
  verify_cmd=""
  if [[ "${STLINK_VERIFY}" != "0" ]]; then
    verify_cmd=" verify"
  fi

  "${openocd_path}" \
    -s "${scripts_path}" \
    -f interface/stlink.cfg \
    -f target/stm32u5x.cfg \
    -c "reset_config srst_nogate connect_assert_srst" \
    -c "adapter speed ${STLINK_FREQ}" \
    -c "init; reset init; program ${image} ${address}${verify_cmd} reset exit"
}

run_make() {
  local target="$1"
  make -j"${MAKE_JOBS}" -f "${ROOT}/tools/firmware.mk" TOOLCHAIN_BIN="$(toolchain_bin)" BUILD_DIR="${BUILD_DIR}" "${target}"
}

build_micropython() {
  local toolchain
  toolchain="$(toolchain_bin)"
  make -j"${MAKE_JOBS}" -C "${ROOT}/micropython/ports/stm32" \
    BOARD=STMCAL_U575 \
    BUILD="${BUILD_DIR}/micropython" \
    CROSS_COMPILE="${toolchain}/arm-none-eabi-" \
    all
}

cmd="${1:-}"
case "${cmd}" in
  build-bootloader)
    run_make bootloader
    ;;
  build-app)
    run_make app
    ;;
  build-micropython)
    build_micropython
    ;;
  build-all)
    run_make all
    build_micropython
    ;;
  stlink-bootloader)
    run_make bootloader
    flash_with_programmer_cli "${BUILD_DIR}/bootloader/stmcal_bootloader.bin" 0x08000000 || \
      flash_with_openocd "${BUILD_DIR}/bootloader/stmcal_bootloader.elf"
    ;;
  stlink-app)
    run_make app
    flash_with_programmer_cli "${BUILD_DIR}/app/stmcal_app.bin" 0x08020000 || \
      flash_with_openocd "${BUILD_DIR}/app/stmcal_app.elf"
    ;;
  stlink-micropython)
    build_micropython
    flash_with_programmer_cli "${BUILD_DIR}/micropython/firmware.bin" 0x08110000 || \
      flash_bin_with_openocd "${BUILD_DIR}/micropython/firmware.bin" 0x08110000
    ;;
  serial-app)
    port="${2:-}"
    address="${3:-0x08020000}"
    if [[ -n "${port}" ]] && looks_like_address "${port}"; then
      address="${port}"
      port=""
    fi
    run_make app
    if [[ -n "${port}" ]]; then
      python "${ROOT}/serial_flasher.py" --address "${address}" "${BUILD_DIR}/app/stmcal_app.bin" "${port}"
    else
      python "${ROOT}/serial_flasher.py" --address "${address}" "${BUILD_DIR}/app/stmcal_app.bin"
    fi
    ;;
  ble-app)
    address="${2:-0x08020000}"
    run_make app
    python "${ROOT}/serial_flasher.py" --ble --address "${address}" "${BUILD_DIR}/app/stmcal_app.bin"
    ;;
  serial-micropython)
    port="${2:-}"
    build_micropython
    if [[ -n "${port}" ]]; then
      python "${ROOT}/serial_flasher.py" --address 0x08110000 "${BUILD_DIR}/micropython/firmware.bin" "${port}"
    else
      python "${ROOT}/serial_flasher.py" --address 0x08110000 "${BUILD_DIR}/micropython/firmware.bin"
    fi
    ;;
  mpy-file)
    script="${2:-}"
    port="${3:-}"
    if [[ -z "${script}" ]]; then
      echo "usage: tools/firmware.sh mpy-file <script.py> [serial-port]" >&2
      exit 2
    fi
    if [[ -n "${port}" ]]; then
      python "${ROOT}/serial_flasher.py" --mpy-file --baud 460800 "${script}" "${port}"
    else
      python "${ROOT}/serial_flasher.py" --mpy-file --baud 460800 "${script}"
    fi
    ;;
  ble-micropython)
    build_micropython
    python "${ROOT}/serial_flasher.py" --ble --address 0x08110000 "${BUILD_DIR}/micropython/firmware.bin"
    ;;
  ble-mpy-file)
    script="${2:-}"
    if [[ -z "${script}" ]]; then
      echo "usage: tools/firmware.sh ble-mpy-file <script.py>" >&2
      exit 2
    fi
    python "${ROOT}/serial_flasher.py" --ble --mpy-file "${script}"
    ;;
  clean)
    run_make clean
    make -j"${MAKE_JOBS}" -C "${ROOT}/micropython/ports/stm32" BOARD=STMCAL_U575 BUILD="${BUILD_DIR}/micropython" clean
    ;;
  *)
    usage
    exit 2
    ;;
esac
