#!/usr/bin/env python3
# SPDX-License-Identifier: AGPL-3.0-only

import argparse
import csv
import json
import math
import os
from pathlib import Path
import socket
import subprocess
import time
from urllib.request import urlopen


ROOT = Path(__file__).resolve().parents[1]
ZONE = 9901
EVENT_SCOPE = {"npc_tick": "global", "player_hit": "solo", "npc_hit": "solo"}


def fixture(directory, npc_delay):
    catalog = directory / "catalog"
    catalog.mkdir()
    (catalog / "player_skills.json").write_text(json.dumps([{
        "TemplateId": 10101, "SkillId": 10100, "HitDelayMs": 90,
        "StageDurationsMs": [150], "AttackRange": 150, "AttackAngle": 360,
    }]), encoding="utf-8")
    (catalog / "npc_skills.json").write_text(json.dumps([{
        "HuntingZoneId": 9, "TemplateId": 501, "Skills": [{
            "SkillId": 1101, "DurationMs": 600, "HitDelayMs": npc_delay, "AttackRange": 150,
        }],
    }]), encoding="utf-8")
    rules = directory / "rules.json"
    rules.write_text(json.dumps({"Npcs": [{
        "Npc": {"HuntingZoneId": 9, "TemplateId": 501}, "Name": "Timing Target",
        "MaxHp": 10000000,
        "Behavior": {
            "Aggressive": True, "AggroRadius": 180, "AttackRange": 150,
            "AttackDamage": 1, "AttackCooldownMs": 700,
        },
        "Spawns": [{"ZoneId": ZONE, "X": 1020, "Y": 1000, "Z": 1000}],
    }]}), encoding="utf-8")
    return catalog, rules


def ports():
    with socket.socket() as game, socket.socket() as status:
        for endpoint in (game, status):
            endpoint.bind(("127.0.0.1", 0))
        return game.getsockname()[1], status.getsockname()[1]


def await_status(port, server):
    deadline = time.monotonic() + 15
    while server.poll() is None and time.monotonic() < deadline:
        try:
            with urlopen(f"http://127.0.0.1:{port}/api/status", timeout=1) as response:
                if response.status == 200:
                    return
        except OSError:
            time.sleep(0.05)
    raise RuntimeError("Server did not become ready")


def run(server_exe, client, directory, catalog, rules, instances, rounds, impacts):
    directory.mkdir()
    game, status = ports()
    database = directory / "fixture.db"
    trace = directory / "timing.csv"
    env = dict(os.environ, TERA_GAME_DATA_PATH=str(catalog),
               TERA_DATACENTER_PATH=str(directory / "missing.dat"),
               TERA_WORLD_CONTENT_PATH=str(directory / "missing.json"),
               TERA_GAMEPLAY_RULES_PATH=str(rules), TERA_SOLO_ZONES=str(ZONE),
               TERA_DB_PATH=str(database), TERA_BIND_ADDRESS="127.0.0.1",
               TERA_PORT=str(game), TERA_STATUS_PORT=str(status),
               TERA_TIMING_TRACE_PATH=str(trace),
               TERA_NPC_IMPACT_DEADLINES="1" if impacts == "deadline" else "0",
               TERA_FALLBACK_USAGE_PATH=str(directory / "fallback_usage.json"))
    env.pop("TERA_OPCODE_MAP", None)
    with (directory / "server.log").open("wb") as log, subprocess.Popen(
        [server_exe, "--managed"], cwd=ROOT, stdin=subprocess.PIPE, stdout=log,
        stderr=subprocess.STDOUT, env=env,
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    ) as server:
        try:
            await_status(status, server)
            subprocess.run(["dotnet", client, database, str(game), str(instances), str(rounds)],
                           check=True, timeout=70)
        finally:
            server.stdin.close()
            try:
                server.wait(timeout=10)
            except subprocess.TimeoutExpired:
                server.kill()
                server.wait()
                raise
        if server.returncode:
            raise RuntimeError("Server failed to finish the timing trace")
    return analyze(trace, instances * rounds)


def distribution(values):
    ordered = sorted(values)
    return {
        **{f"p{q}": ordered[math.ceil(q / 100 * len(ordered)) - 1] for q in (50, 95, 99)},
        "max": ordered[-1],
    }


def analyze(path, expected_hits):
    events = {event: [] for event in EVENT_SCOPE}
    dropped = None
    with path.open(newline="", encoding="utf-8") as source:
        for row in csv.DictReader(source):
            event = row["event"]
            if event == "dropped":
                dropped = int(row["applied_us"])
                continue
            due, dispatch, applied = (int(row[key]) for key in ("due_us", "dispatch_us", "applied_us"))
            expected_zone = 0 if event == "npc_tick" else ZONE
            if row["scope"] != EVENT_SCOPE[event] or int(row["zone"]) != expected_zone or not due <= dispatch <= applied:
                raise RuntimeError(f"Unexpected timing record in {path}: {row}")
            events[event].append((dispatch - due, applied - dispatch, applied - due))
    if dropped != 0 or len(events["player_hit"]) != expected_hits or not all(events.values()):
        raise RuntimeError(f"Unexpected hit counts or incomplete trace in {path}")
    return {
        event: {"count": len(values), **{
            phase: distribution([sample[index] for sample in values])
            for index, phase in enumerate(("due_to_dispatch_us", "dispatch_to_applied_us", "due_to_applied_us"))
        }}
        for event, values in events.items()
    }


def main():
    parser = argparse.ArgumentParser(description="Measure combat deadlines on a headless local Rust server.")
    parser.add_argument("--output", type=Path, required=True, help="New directory for outputs")
    parser.add_argument("--instances", type=int, nargs="+", default=[1, 8, 32])
    parser.add_argument("--trials", type=int, default=3)
    parser.add_argument("--rounds", type=int, default=24)
    parser.add_argument("--npc-hit-delay-ms", type=int, default=350, choices=range(150, 501),
                        metavar="150..500")
    parser.add_argument("--npc-impacts", choices=("tick", "deadline"), default="tick")
    parser.add_argument("--server", type=Path,
                        default=ROOT / "target/release" / ("tera-server.exe" if os.name == "nt" else "tera-server"))
    args = parser.parse_args()
    if min(*args.instances, args.trials, args.rounds) < 1:
        parser.error("Instance counts, trials and rounds must be positive")
    project = ROOT / "benchmarks/CombatDeadlines"
    subprocess.run(["dotnet", "build", project / "CombatDeadlines.csproj", "-c", "Release", "--nologo"],
                   check=True)
    client = project / "bin/Release/net9.0/CombatDeadlines.dll"
    output = args.output.resolve()
    output.mkdir()
    catalog, rules = fixture(output, args.npc_hit_delay_ms)
    runs = []
    for instances in args.instances:
        for trial in range(1, args.trials + 1):
            directory = output / f"{instances:02d}-instances-trial-{trial}"
            metrics = run(args.server.resolve(), client, directory, catalog, rules,
                          instances, args.rounds, args.npc_impacts)
            result = {"instances": instances, "trial": trial,
                      "npc_impacts": args.npc_impacts,
                      "npc_hit_delay_ms": args.npc_hit_delay_ms, "events": metrics}
            runs.append(result)
            print(json.dumps(result), flush=True)
    (output / "summary.json").write_text(json.dumps(runs, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
