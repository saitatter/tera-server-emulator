# SPDX-License-Identifier: AGPL-3.0-only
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

with tempfile.TemporaryDirectory() as temp:
    exe = str(pathlib.Path(temp) / ("crypto.exe" if platform.system() == "Windows" else "crypto"))
    print(platform.platform(), platform.processor())
    print(run("rustc", "--version").strip(), run("dotnet", "--version").strip())
    subprocess.check_call(["rustc", "--edition=2024", "-O", "benchmarks/crypto.rs", "-o", exe], cwd=root)
    project = "benchmarks/csharp/CryptoBench.csproj"
    subprocess.check_call(["dotnet", "build", project, "-c", "Release", "--nologo"], cwd=root)
    rust = parse(run(exe))
    cs = parse(run("dotnet", "benchmarks/csharp/bin/Release/net9.0/CryptoBench.dll"))
    print("| Workload | Bytes | Rust median ns/op | C# median ns/op | C# / Rust |")
    print("|---|---:|---:|---:|---:|")
    for key in rust:
        r, c = statistics.median(rust[key]), statistics.median(cs[key])
        print(f"| {key[0]} | {key[1]} | {r*1e9:.1f} | {c*1e9:.1f} | {c/r:.2f}x |")
