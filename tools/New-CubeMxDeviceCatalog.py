"""离线生成 CubeMX 扩展目录。只提取器件事实，不打包厂商工具、模板或 SDK。"""
import argparse
import hashlib
import json
from collections import Counter
from pathlib import Path
import xml.etree.ElementTree as ET


# 与当前 arm.gnu 的 OpenOCD e5888bda3 驱动逐组核对，未知 die 不继承同系列配置。
# 每行是系列、DBGMCU_IDCODE、Flash 容量寄存器、驱动已实现的硅片标识。
GUARDS = [
    ("C0", 0x40015800, 0x1FFF75A0, "443 453 44C 493 44D"),
    ("F0", 0x40015800, 0x1FFFF7CC, "440 444 445 448 442"),
    ("F2", 0xE0042000, 0x1FFF7A22, "411"),
    ("F3", 0xE0042000, 0x1FFFF7CC, "422 446 432 438 439"),
    ("F7", 0xE0042000, 0x1FF0F442, "449 451"),
    ("F7", 0xE0042000, 0x1FF07A22, "452"),
    ("G0", 0x40015800, 0x1FFF75E0, "456 460 466 467"),
    ("G4", 0xE0042000, 0x1FFF75E0, "468 469 479"),
    ("H7", 0x5C001000, 0x1FF1E880, "450 483"),
    ("H7", 0x5C001000, 0x08FFF80C, "480"),
    ("L0", 0x40015800, 0x1FF8007C, "417 425 447 457"),
    ("L1", 0xE0042000, 0x1FF8004C, "416 429"),
    ("L1", 0xE0042000, 0x1FF800CC, "427 436 437"),
    ("L4", 0xE0042000, 0x1FFF75E0, "415 435 461 462 464 470 471"),
    ("L5", 0xE0044000, 0x0BFA05E0, "472"),
    # U0 的旧 CubeProgrammer XML 使用了不同地址。以 ST CMSIS 和 OpenOCD 的共同值为准。
    ("U0", 0x40015800, 0x1FFF3EA0, "459"),
    ("U0", 0x40015800, 0x1FFF6EA0, "489"),
    ("U3", 0xE0044000, 0x0BFA07A0, "454"),
    ("U5", 0xE0044000, 0x0BFA07A0, "455 476 481 482"),
]


def target(series, die, flash):
    if series == "H7":
        return "stm32h7x_dual_bank" if die in ("450", "480") and flash >= 1024 else "stm32h7x"
    if series == "L0":
        return "stm32l0_dual_bank" if die == "447" and flash >= 128 else "stm32l0"
    if series == "L1":
        return "stm32l1x_dual_bank" if die in ("436", "437") else "stm32l1"
    return "stm32" + series.lower() + "x"


def read_pdsc(tree):
    # PDSC 的设备继承族/子族定义，不能跨兄弟型号借用内存或浮点配置。
    entries = {}

    def visit(node, processor, define, memory, multi):
        processor, memory = processor.copy(), memory.copy()
        cores = node.findall("processor")
        multi |= len(cores) > 1
        for child in cores:
            processor.update(child.attrib)
        for child in node.findall("compile"):
            define = child.get("define", define)
        for child in node.findall("memory"):
            if "start" in child.attrib and "size" in child.attrib:
                memory[int(child.get("start"), 0)] = int(child.get("size"), 0)
        key = node.get("Dvariant") or node.get("Dname")
        if key:
            entries[key] = (processor, define, memory, multi)
        for child in node:
            if child.tag in ("family", "subFamily", "device", "variant"):
                visit(child, processor, define, memory, multi)

    visit(tree.find("devices"), {}, "", {}, False)
    return entries


def generate(args):
    hashes, guards, devices = {}, {}, []

    def read(path):
        data = path.read_bytes()
        hashes[path.name] = hashlib.sha256(data).hexdigest()
        return ET.fromstring(data)

    for family, debug, address, ids in GUARDS:
        for die in ids.split():
            db = read(args.programmer / f"STM32_Prog_DB_0x{die}.xml")
            if int(db.findtext(".//DeviceID"), 0) != int(die, 16):
                raise ValueError("Device ID mismatch " + die)
            registers = {int(node.get("address"), 0) for node in db.iter()
                         if node.tag.lower() == "flashsize" and "address" in node.attrib}
            if family != "U0" and registers != {address}:
                raise ValueError("Conflicting Flash size register " + die)
            guards[family, die] = (debug, address)

    for family in read(args.mcu / "families.xml").findall("Family"):
        series = family.get("Name").removeprefix("STM32").rstrip("+")
        if series not in {row[0] for row in GUARDS} | {"H5", "N6", "WB", "WB0", "WL", "WL3", "WBA"}:
            continue
        suffix = "x" if series in ("WB0", "WL3") else "xx"
        pdsc = read_pdsc(read(args.pdsc / f"Keil.STM32{series}{suffix}_DFP.pdsc"))
        for item in family.iter("Mcu"):
            part, name, rpn = (item.get(k) for k in ("RefName", "Name", "RPN"))
            die = read(args.mcu / (name + ".xml")).findtext("{*}Die").removeprefix("DIE")
            cores = [c.text.split()[-1] for c in item.findall("Core")]
            flash = int(item.findtext("Flash"))
            row = dict(part=part, selector=name, id=rpn, series=series, core="/".join(cores), flashKiB=flash)
            devices.append(row)
            device = pdsc.get(part) or pdsc.get(part + "TR") or pdsc.get(rpn)
            if len(cores) != 1 or (device and device[3]):
                row.update(block="multi")
                continue
            if not flash:
                row.update(block="external")
                continue
            if (series, die) not in guards:
                row.update(block="driver")
                continue
            if not device:
                row.update(block="unconfirmed")
                continue
            proc, macro, memory, _ = device
            banks = sorted((start, length) for start, length in memory.items() if 0x08000000 <= start < 0x08800000)
            # 仅使用精确一致的内置程序区。H7 允许两个不连续的 bank，绝不能把空洞算作 Flash。
            if not banks or banks[0][0] != 0x08000000 or sum(size for _, size in banks) != flash * 1024:
                row.update(block="flash")
                continue
            if len(banks) > 1 and banks != [(0x08000000, flash * 512), (0x08100000, flash * 512)]:
                raise ValueError("Unsupported bank layout " + part)
            fpu = proc.get("Dfpu")
            if (proc.get("Dcore") != cores[0] or fpu not in ("1", "SP_FPU", "DP_FPU", "0", "NO_FPU")
                    or macro[:9].upper() != part[:9].upper() or 0x20000000 not in memory):
                row.update(block="unconfirmed")
                continue
            # 只合并紧邻的 SRAM。H7 用默认的 AXI SRAM，L4 的独立 SRAM2 不能补入第一段。
            ram = 0x24000000 if series == "H7" else 0x20000000
            size = memory[ram]
            while memory.get(ram + size, 0) > 0:
                size += memory[ram + size]
            script = target(series, die, flash)
            cfg = args.targets / (script + ".cfg")
            hashes[cfg.name] = hashlib.sha256(cfg.read_bytes()).hexdigest()
            debug, address = guards[series, die]
            row.update(cmsis=macro, fpu=fpu not in ("0", "NO_FPU"), ramOrigin=ram, ramBytes=size,
                       die=int(die, 16), idRegister=debug, sizeRegister=address, script=script,
                       split=len(banks) == 2 and banks[0][0] + banks[0][1] != banks[1][0])
    if len({r["part"].upper() for r in devices}) != len(devices):
        raise ValueError("Duplicate part")
    sources = {k: v for k, v in sorted(hashes.items()) if k.endswith((".pdsc", ".cfg")) or k == "families.xml"}
    sources["allInputs"] = hashlib.sha256(json.dumps(hashes, sort_keys=True).encode()).hexdigest()
    lines = [json.dumps(r, separators=(",", ":")) for r in sorted(devices, key=lambda r: r["part"])]
    args.output.write_text('{"version":1,"sources":' + json.dumps(sources, indent=2) +
                           ',"devices":[\n' + ",\n".join(lines) + '\n]}\n', encoding="utf-8", newline="\n")
    print(len(devices), Counter(r.get("block", "enabled") for r in devices))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("mcu", "pdsc", "programmer", "targets", "output"):
        parser.add_argument("--" + name, type=Path, required=True)
    generate(parser.parse_args())
