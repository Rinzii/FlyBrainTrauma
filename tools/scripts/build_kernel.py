import pathlib
import subprocess
import sys

STAGES = ("open", "advance", "deliver", "settle")


def hip(compiler, source, output):
    image = output.with_suffix(".hsaco")
    subprocess.run([compiler, "--no-default-config", "-x", "hip", "--offload-device-only", "--no-gpu-bundle-output",
                    "--offload-arch=gfx1030", "-nogpuinc", "-nogpulib", "-ffp-contract=off", "-fno-fast-math",
                    "-mcode-object-version=5", "-ffreestanding", "-std=c++20", "-O3", "-c", source, "-o", image], check=True)
    code = image.read_bytes()

    if code[:6] != b"\x7fELF\x02\x01" or code[16:20] != b"\x03\x00\xe0\x00" or b"gfx1030" not in code:
        raise ValueError("Expected a linked gfx1030 AMDGPU code object")

    return code, [f"fbt_{stage}_{width}" for stage in STAGES for width in (128, 256, 512, 1024)]


def cuda(compiler, source, output):
    image = output.with_suffix(".ptx")
    subprocess.run([compiler, "--no-default-config", "-x", "cuda", "--offload-device-only", "--offload-arch=sm_60",
                    "--cuda-feature=+ptx60", "-nogpuinc", "-nogpulib", "-ffp-contract=off", "-fno-fast-math",
                    "-ffreestanding", "-std=c++20", "-O3", "-S", source, "-o", image], check=True)
    code = image.read_bytes()

    if b".version 6.0" not in code or b".target sm_60" not in code:
        raise ValueError("Expected PTX 6.0 for sm_60")

    return code + b"\0", [f"fbt_{stage}" for stage in STAGES]


def metal(compiler, source, output):
    air = output.with_suffix(".air")
    image = output.with_suffix(".metallib")
    subprocess.run([compiler, "--sdk", "macosx", "metal", "-std=metal4.0", "-mmacosx-version-min=27.0",
                    "-fmetal-math-mode=safe", "-ffp-contract=off", "-fno-fast-math", "-O3", "-c", source, "-o", air], check=True)
    subprocess.run([compiler, "--sdk", "macosx", "metallib", air, "-o", image], check=True)
    code = image.read_bytes()

    if not code.startswith(b"MTLB"):
        raise ValueError("Expected a Metal library")

    return code, [f"fbt_{stage}" for stage in STAGES]


def build(compiler, source, output):
    output = pathlib.Path(output)
    compile_kernel = {".hip": hip, ".cuda": cuda, ".metal": metal}[pathlib.Path(source).suffix]
    code, kernels = compile_kernel(compiler, source, output)

    for kernel in kernels:
        if kernel.encode() not in code:
            raise ValueError(f"Missing kernel {kernel}")

    with output.open("w", encoding="ascii", newline="\n") as header:
        header.write("alignas(4096) static constexpr unsigned char fbt_kernel[] = {\n")
        for offset in range(0, len(code), 24):
            header.write(",".join(map(str, code[offset:offset + 24])) + ",\n")
        header.write("};\n")


if __name__ == "__main__":
    build(*sys.argv[1:])
