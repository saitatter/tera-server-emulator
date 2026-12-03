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

subprocess.check_call(["cargo", "build", "--release", "--locked", "-p", "tera-server", "--example", "perf"], cwd=root)
rust = parse(run("cargo", "run", "--quiet", "--release", "--locked", "-p", "tera-server", "--example", "perf"))
print("| Workload | Clients | Rust ops/s | Rust RTT p50/p95/p99 us |")
print("|---|---:|---:|---|")
for key, r in rust.items():
    rtt = "/".join(f"{v:.1f}" for v in r[1:]) if key[0].startswith("tcp") else "-"
    print(f"| {key[0]} | {key[1]} | {r[0]:.0f} | {rtt} |")
