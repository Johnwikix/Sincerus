'''Optional, offline commercial reference for MqaVerification. See README.md.

Only the pinned ARM64 library is accepted. No guest system calls, hardware,
network, APK installation, patches to executable instructions or license stubs.
'''
import argparse
import hashlib
import io
import json
from pathlib import Path
import struct
import subprocess
import tempfile
import zipfile

import numpy as np
import soundfile as sf
import unicorn as uc
from elftools.elf.elffile import ELFFile
from unicorn.arm64_const import (
    UC_ARM64_REG_LR as LR, UC_ARM64_REG_PC as PC,
    UC_ARM64_REG_SP as SP, UC_ARM64_REG_X0 as X0,
)

BASE, STACK, TRAP = 0x100000, 0x400000, 0x800000
END = TRAP + 0xFF0
ENV, INPUT, OUTPUT, HEAP = 0x900000, 0xA00000, 0xB00000, 0x1000000
LIBRARY = "lib/arm64-v8a/libfiioa-jni.so"
PIN = "2e4f88297a5070f69dbead3d0ce3d594f31a454def9ada9010f56f22d7f6369a"
FUNC = [0, 0x86F8, 0x8944, 0x86EC, 0x86E0, 0x86D4, 0x86C8, 0x86BC, 0x86B0, 0x8768, 0x8694]


class Arm:
    '''One isolated AArch64 address space and a single synchronous JNI caller.'''

    def __init__(self, apk):
        with zipfile.ZipFile(apk) as archive:
            entry = archive.getinfo(LIBRARY)
            if entry.file_size != 234824:
                raise ValueError("Unexpected library size")
            data = archive.read(entry)
        if hashlib.sha256(data).hexdigest() != PIN:
            raise ValueError("Unsupported ARM64 build")
        elf = ELFFile(io.BytesIO(data))
        self.u = u = uc.Uc(uc.UC_ARCH_ARM64, uc.UC_MODE_ARM)
        self.heap = HEAP
        self.sizes, self.free, self.tls, self.imports = {}, {}, {}, {}
        self.key = 0
        rw = uc.UC_PROT_READ | uc.UC_PROT_WRITE
        rx = uc.UC_PROT_READ | uc.UC_PROT_EXEC
        for seg in elf.iter_segments():
            if seg["p_type"] != "PT_LOAD":
                continue
            start = BASE + seg["p_vaddr"]
            size = (seg["p_memsz"] + (start & 4095) + 4095) & ~4095
            u.mem_map(start & ~4095, size, rx if seg["p_flags"] == 5 else rw)
            u.mem_write(start, seg.data())
        for addr, size in [(STACK, 0x200000), (ENV, 0x3000), (INPUT, 0x100000),
                           (OUTPUT, 0x100000), (HEAP, 0x4000000)]:
            u.mem_map(addr, size, rw)
        u.mem_map(TRAP, 4096, rx)
        u.mem_write(TRAP, b"\xc0\x03\x5f\xd6" * 1024)  # RET for imported functions
        dyn = elf.get_section_by_name(".dynsym")
        for section in [".rela.dyn", ".rela.plt"]:
            for r in elf.get_section_by_name(section).iter_relocations():
                at = BASE + r["r_offset"]
                if r["r_info_type"] == 1027:  # R_AARCH64_RELATIVE
                    self.write64(at, BASE + r["r_addend"])
                    continue
                name = dyn.get_symbol(r["r_info_sym"]).name
                if name == "__stack_chk_guard":
                    self.write64(at, ENV + 0x1800)
                    self.write64(ENV + 0x1800, 0x682A1E793E8B00)
                else:
                    ptr = TRAP + 4 * len(self.imports)
                    self.imports[ptr] = name
                    self.write64(at, ptr)

        self.write64(ENV, ENV + 0x100)
        self.write64(ENV + 0x830, TRAP + 0x400)  # JNIEnv slot 230
        self.imports[TRAP + 0x400] = "GetDirectBufferAddress"
        u.hook_add(uc.UC_HOOK_CODE, self.libc, begin=TRAP, end=END - 4)
        u.reg_write(SP, STACK + 0x1FFE00)
        for at in range(0x44B90, 0x44BB0, 8):  # .init_array
            entry = self.read64(BASE + at)
            if entry:
                self.call(entry)
        for index, entry in enumerate(FUNC[1:]):
            if self.read64(BASE + 0x48BC8 + 24 * index + 16) != BASE + entry:
                raise RuntimeError("JNI registration mismatch")

    def write64(self, at, value):
        self.u.mem_write(at, struct.pack("<Q", value))

    def read64(self, at):
        return struct.unpack("<Q", self.u.mem_read(at, 8))[0]

    def alloc(self, size, align=16):
        n = (max(1, size) + 15) & ~15
        if self.free.get((n, align)):
            ptr = self.free[n, align].pop()
        else:
            ptr = (self.heap + align - 1) & -align
            self.heap = ptr + n
            if self.heap > HEAP + 0x4000000:
                raise MemoryError(n)
        self.sizes[ptr] = (n, align)
        return ptr

    def libc(self, u, addr, size, user):
        name = self.imports[addr]
        a, b, c = (u.reg_read(X0 + i) for i in range(3))
        ret = 0
        if name == "GetDirectBufferAddress":
            if b not in (INPUT, OUTPUT):
                raise ValueError("Unknown direct buffer")
            ret = b
        elif name == "strlen":
            while ret < 65536 and u.mem_read(a + ret, 1)[0]:
                ret += 1
            if ret == 65536:
                raise ValueError("Unterminated string")
        elif name == "malloc":
            ret = self.alloc(a)
        elif name == "memalign":
            ret = self.alloc(b, a)
        elif name == "free":
            if a:
                self.free.setdefault(self.sizes.pop(a), []).append(a)
        elif name in ("memset", "memcpy", "memmove"):
            if c > 0x4000000:
                raise ValueError("Excessive memory operation")
            if c:
                data = bytes([b & 255]) * c if name == "memset" else bytes(u.mem_read(b, c))
                u.mem_write(a, data)
            ret = a
        elif name == "pthread_key_create":
            self.key += 1
            u.mem_write(a, struct.pack("<I", self.key))
        elif name == "pthread_getspecific":
            ret = self.tls.get(a, 0)
        elif name == "pthread_setspecific":
            self.tls[a] = b
        elif name not in ("pthread_mutex_init", "pthread_mutex_lock", "pthread_mutex_unlock",
                          "pthread_mutex_destroy", "__cxa_atexit", "__android_log_print"):
            raise RuntimeError(f"Unsupported import {name} at {u.reg_read(LR) - BASE:#x}")
        u.reg_write(X0, ret)

    def call(self, address, *args):
        for i, value in enumerate(args):
            self.u.reg_write(X0 + i, value)
        self.u.reg_write(LR, END)
        self.u.emu_start(address, END)
        if self.u.reg_read(PC) != END:
            raise RuntimeError("Unexpected guest exit")
        return self.u.reg_read(X0) & 0xFFFFFFFF

    def jni(self, number, *args):
        return self.call(BASE + FUNC[number], ENV, 0, *args)


def capture(apk, wav, core_path, jni_path):
    '''Observe both channels entering the native CRC routine, independently of func9.'''
    arm = Arm(apk)
    guest = arm.u
    crc_count = 0
    crc_failures = []
    paths = {}
    states = []
    frames = 0
    calls = 0
    started = False

    def checksum(u, address, size, user):
        nonlocal crc_count
        actual = u.reg_read(X0 + 8) & 0xFFFFFFFF
        expected = u.reg_read(X0 + 9) & 0xFFFFFFFF
        crc_count += 1
        if actual != expected:
            crc_failures.append([crc_count, f"{actual:08x}", f"{expected:08x}"])

    def tap(u, address, size, user):
        nonlocal frames
        count = u.reg_read(X0 + 3) & 0xFFFFFFFF
        caller = u.reg_read(LR) - BASE
        if count > 4096 or caller not in (0x1F104, 0x1F65C, 0x1ED0C):
            raise ValueError("Unexpected native output call")
        key = f"{caller:x}/{u.reg_read(X0 + 4) & 1}"
        paths[key] = paths.get(key, 0) + count
        if count:
            pair = np.empty((count, 2), dtype="<i4")
            for ch in (0, 1):
                buf = u.mem_read(u.reg_read(X0 + 1 + ch), count * 4)
                pair[:, ch] = np.frombuffer(buf, dtype="<i4")
            core.write(pair.tobytes())
            frames += count

    def predictor(u, address, size, user):
        nonlocal started
        started = True
        u.hook_del(prediction_hook)

    with sf.SoundFile(wav) as src, core_path.open("xb") as core, jni_path.open("xb") as jni:
        init = arm.jni(1, 1, 1, src.samplerate)
        block = arm.jni(8)
        if (init, arm.jni(7), block) != (512, 512, 64):
            raise RuntimeError("Unexpected JNI block sizes")
        guest.hook_add(uc.UC_HOOK_CODE, tap, begin=BASE + 0x1EAEC, end=BASE + 0x1EAEC)
        guest.hook_add(uc.UC_HOOK_CODE, checksum, begin=BASE + 0x1EBCC, end=BASE + 0x1EBCC)
        prediction_hook = guest.hook_add(uc.UC_HOOK_CODE, predictor, begin=BASE + 0x26318, end=BASE + 0x26318)
        # Right-justified signed PCM24 in, left-justified PCM24 out. No padding at EOF.
        for start in range(0, src.frames, 131072):
            chunk = (src.read(131072, dtype="int32") >> 8).astype("<i4").tobytes()
            for offset in range(0, len(chunk), block * 8):
                data = chunk[offset:offset + block * 8]
                guest.mem_write(INPUT, data)
                words = arm.jni(2, INPUT, len(data))
                drain(arm, words, jni)
                if calls < 32 or calls % 128 == 0:
                    state = [arm.jni(i) for i in range(3, 7)]
                    if not states or state != states[-1][1]:
                        states.append([start + offset // 8, state])
                calls += 1
        tail_words = arm.jni(10)
        drain(arm, tail_words, jni)
        end_state = [arm.jni(i) for i in range(3, 7)]
    return dict(core_frames=frames, call_paths=paths, input_calls=calls, tail_words=tail_words,
                predictor_seen=started, sampled_states=states, final_state=end_state,
                crc_checks=crc_count, crc_failures=crc_failures)


def drain(arm, words, dest):
    if words > 0x40000 or words % 2:
        raise ValueError("Invalid output size")
    if words:
        arm.jni(9, OUTPUT)
        dest.write(arm.u.mem_read(OUTPUT, words * 4))


def carrier(flac, wav):
    with flac.open("rb") as f:
        header = f.read(42)
        if header[:4] != b"fLaC" or (header[4] & 127) or header[5:8] != b"\0\0\x22":
            raise ValueError("Expected native FLAC with STREAMINFO")
        f.seek(0)
        source_hash = hashlib.file_digest(f, "sha256").hexdigest()
    declared = int.from_bytes(header[18:26], "big") & ((1 << 36) - 1)
    md5 = hashlib.md5(usedforsecurity=False)
    frames = 0
    with sf.SoundFile(flac) as src:
        if src.channels != 2 or src.subtype != "PCM_24" or src.samplerate not in (44100, 48000):
            raise ValueError("Expected stereo PCM24 FLAC at 44.1 or 48 kHz")
        if not 0 < declared <= (2**32 - 37) // 12:
            raise ValueError("Unknown or oversized FLAC length")
        with sf.SoundFile(wav, "x", samplerate=src.samplerate, channels=2, subtype="PCM_24") as dst:
            for block in src.blocks(131072, dtype="int32"):
                frames += len(block)
                if frames > declared or np.any(block & 255):
                    raise ValueError("Unexpected frame count or low bits")
                md5.update(block.astype("<i4", copy=False).view("u1").reshape(-1, 4)[:, 1:].tobytes())
                dst.write(block)
    if frames != declared or md5.digest() != header[26:42]:
        raise ValueError("Decoded PCM does not match FLAC STREAMINFO")
    return dict(sha256=source_hash, pcm_md5=md5.hexdigest(), frames=frames)


def core_pass(source, reference, comparison):
    # Count observed native checks separately. A missing hook is not a pass.
    return (comparison["Status"] == "CORE_PCM_MATCH"
            and reference["predictor_seen"]
            and not reference["crc_failures"]
            and 0 < reference["crc_checks"] == comparison["Candidate"]["OutputCrcChecks"]
            and reference["core_frames"] == source["frames"] * 2
            and all(path in ("1f104/1", "1f65c/1") or not count
                    for path, count in reference["call_paths"].items()))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("apk", type=Path)
    parser.add_argument("flac", type=Path)
    parser.add_argument("tool", type=Path, help="Trusted local build of MqaVerification.dll")
    args = parser.parse_args()
    if not args.tool.is_file():
        parser.error("Build the verification tool first")
    with tempfile.TemporaryDirectory(prefix="FiioReference-") as folder:
        root = Path(folder)
        wav, tap, jni = root / "carrier.wav", root / "core.raw", root / "jni.raw"
        source = carrier(args.flac, wav)
        reference = capture(args.apk, wav, tap, jni)
        result = subprocess.run(["dotnet", args.tool.resolve(), "compare-fiio", wav, tap, jni],
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=900)
        if result.returncode not in (0, 1):
            raise RuntimeError(result.stderr.decode(errors="replace"))
        comparison = json.loads(result.stdout or result.stderr)
        valid = result.returncode == 0 and core_pass(source, reference, comparison)
        print(json.dumps(dict(library_sha256=PIN, unicorn=uc.__version__, libsndfile=sf.__libsndfile_version__,
                              source=source, reference=reference, comparison=comparison,
                              core_pass=valid), indent=2))
        return 0 if valid else 1


if __name__ == "__main__":
    raise SystemExit(main())
