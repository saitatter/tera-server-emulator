# SPDX-License-Identifier: AGPL-3.0-only
import csv
import pathlib
import statistics
import subprocess

root = pathlib.Path(__file__).resolve().parents[1]
def run(*args):
    return subprocess.check_output(args, cwd=root, text=True)
def parse(output):
    groups = {}
    for name, clients, count, seconds, p50, p95, p99 in csv.reader(output.splitlines()):
        groups.setdefault((name, int(clients)), []).append(
            (int(count) / float(seconds), float(p50), float(p95), float(p99)))
    return {key: tuple(map(statistics.median, zip(*rows))) for key, rows in groups.items()}

project = "benchmarks/server-csharp/ServerBench.csproj"
subprocess.check_call(["cargo", "build", "--release", "--locked", "-p", "tera-server", "--example", "perf"], cwd=root)
subprocess.check_call(["dotnet", "build", project, "-c", "Release", "--nologo"], cwd=root)
rust = parse(run("cargo", "run", "--quiet", "--release", "--locked", "-p", "tera-server", "--example", "perf"))
cs = parse(run("dotnet", "benchmarks/server-csharp/bin/Release/net9.0/ServerBench.dll"))
cs10 = parse(run("dotnet", "benchmarks/server-csharp/bin/Release/net10.0/ServerBench.dll"))
print("| Workload | Clients | Rust ops/s | .NET 9 ops/s | .NET 10 ops/s | Rust/.NET 10 | .NET 10/.NET 9 | Rust RTT us | .NET 9 RTT us | .NET 10 RTT us |")
print("|---|---:|---:|---:|---:|---:|---:|---|---|---|")
for key, r in rust.items():
    c = cs[key]
    d = cs10[key]
    fmt = lambda values: "/".join(f"{v:.1f}" for v in values[1:]) if key[0].startswith("tcp") else "-"
    print(f"| {key[0]} | {key[1]} | {r[0]:.0f} | {c[0]:.0f} | {d[0]:.0f} | {r[0]/d[0]:.2f}x | {d[0]/c[0]:.2f}x | {fmt(r)} | {fmt(c)} | {fmt(d)} |")
