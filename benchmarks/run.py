# SPDX-License-Identifier: AGPL-3.0-only
import argparse
import csv
import pathlib
import platform
import statistics
import subprocess
import tempfile

root = pathlib.Path(__file__).resolve().parents[1]
def run(*args):
    return subprocess.check_output(args, cwd=root, text=True)
def parse(output):
    groups = {}
    for name, size, count, seconds in csv.reader(output.splitlines()):
        groups.setdefault((name, int(size)), []).append(float(seconds) / int(count))
    return groups

parser = argparse.ArgumentParser()
parser.add_argument("--pgo", action="store_true", help="Also test profile-guided optimization (requires llvm-profdata on PATH)")
args = parser.parse_args()

with tempfile.TemporaryDirectory() as temp:
    exe = str(pathlib.Path(temp) / ("crypto.exe" if platform.system() == "Windows" else "crypto"))
    print(platform.platform(), platform.processor())
    print(run("rustc", "--version").strip())
    command = ["rustc", "--edition=2024", "-O", "benchmarks/crypto.rs", "-o", exe]
    def compile_rust(*flags):
        subprocess.check_call(command + list(flags), cwd=root)

    compile_rust()
    variants = {"Rust portable": parse(run(exe))}
    compile_rust("-C", "lto=fat", "-C", "codegen-units=1")
    variants["Rust LTO"] = parse(run(exe))
    native_flags = ["-C", "lto=fat", "-C", "codegen-units=1", "-C", "target-cpu=native"]
    compile_rust(*native_flags)
    variants["Rust native LTO"] = parse(run(exe))
    if args.pgo:
        profile = pathlib.Path(temp) / "profile"
        profile.mkdir()
        compile_rust(*native_flags, "-C", f"profile-generate={profile}")
        run(exe)
        merged = pathlib.Path(temp) / "merged.profdata"
        subprocess.check_call(["llvm-profdata", "merge", "-o", str(merged), *map(str, profile.glob("*.profraw"))])
        compile_rust(*native_flags, "-C", f"profile-use={merged}")
        variants["Rust native LTO PGO"] = parse(run(exe))
    baseline_name = "Rust portable"
    baseline = variants[baseline_name]
    print(f"| Workload | Bytes | Variant | Median ns/op | {baseline_name} / variant |")
    print("|---|---:|---|---:|---:|")
    for key in baseline:
        b = statistics.median(baseline[key])
        for name, results in variants.items():
            r = statistics.median(results[key])
            print(f"| {key[0]} | {key[1]} | {name} | {r*1e9:.1f} | {b/r:.2f}x |")
