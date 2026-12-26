import argparse
import csv
import hashlib
import json
import os
import platform
import pty
import secrets
import select
import signal
import subprocess
import time
import xml.etree.ElementTree as ET
from pathlib import Path


def stage(destination, template, packages, bots):
    if destination.exists():
        raise FileExistsError(destination)

    destination.mkdir(parents=True)
    excluded = {"config_player.xml", "serversettings.xml", "LocalMods", "ClientPermissions.xml", "ServerLogs",
                "CrashReports", "SubmarineEditorBackup", "WorkshopMods", "screen.png", "save", "Screenshots"}
    files = [child for child in template.iterdir() if child.name not in excluded and not child.is_symlink()]
    subprocess.run(["cp", "-cR", *files, destination], check=True)
    (destination / "LocalMods").mkdir()
    config = ET.parse(template / "config_player.xml")
    regular = config.find(".//regularpackages")
    regular.clear()

    for mod in packages:
        subprocess.run(["cp", "-cR", mod, destination / "LocalMods" / mod.name], check=True)
        ET.SubElement(regular, "package", path=f"LocalMods/{mod.name}/filelist.xml")

    config.write(destination / "config_player.xml", encoding="utf-8", xml_declaration=True)
    settings = ET.parse(template / "serversettings.xml")
    settings.getroot().attrib.update(BotCount=str(bots), MaxBotCount=str(max(16, bots)), RandomizeSeed="False",
                                     BotSpawnMode="Normal", AutoRestart="False", SelectedSubmarine="Azimuth",
                                     IsPublic="False", EnableUPnP="False")
    settings.write(destination / "serversettings.xml", encoding="utf-8", xml_declaration=True)


def measured(path, seal, args):
    if not path.is_file() or not seal:
        return False

    with path.open("rb") as frames:
        next(frames, None)
        if seal == f"{args.ticks} crew ticks complete":
            final = f"{args.ticks},".encode()
            return sum(line.startswith(final) for line in frames) == args.bodies

        if seal == f"{args.ticks} ladder ticks":
            return sum(1 for _ in frames) == args.ticks

        count = args.warm + args.ticks
        return seal.startswith(f"{count} ticks, ") and sum(1 for _ in frames) == count


def run(destination, args):
    case = destination / "game"
    packages = []
    if args.mode != "vanilla":
        packages.append(args.harness)
        if args.mode != "timer":
            packages.append(args.package / "FlyBrainTrauma")
            if args.overlay:
                packages.append(args.overlay / "FlyBrainOverlay")

    stage(case, args.template.resolve(), packages, args.bodies)
    path = destination / "frames.csv"
    memory = destination / "memory"
    env = dict(os.environ, FBT_MEMORY_ROOT=str(memory), FBT_SERVER_ID="profile", FBT_PROBE=str(path),
               FBT_BENCH_TICKS=str(args.ticks), FBT_BENCH_WARM=str(args.warm), FBT_BENCH_COUNT=str(args.bodies),
               FBT_BENCH_MODE=args.mode, FBT_BENCH_SAVES=args.saves, FBT_BENCH_SCRIPT=args.script)
    if args.capture:
        env["FBT_RECORD"] = str(destination / "input.bin")
    if args.backend:
        env["FBT_BACKEND"] = args.backend

    opts = ["./DedicatedServer", "-simpleio", "-name", "FBTPrivateBench", "-port", str(args.port),
            "-queryport", str(args.port+1), "-public", "False", "-enableupnp", "false", "-password", secrets.token_hex(15)]
    ready = None
    finished = None
    ending = None
    ended = False
    quit_at = None
    quitting = None
    seal = None
    errors = []
    shutdown = []
    issued = False
    forced = False
    buffer = b""
    spoken = 0
    warnings = []
    stats = dict(os=platform.platform(), mode=args.mode, bodies=args.bodies, seed=args.seed,
                 warm=args.warm, ticks=args.ticks, packages=[mod.name for mod in packages],
                 game=hashlib.sha256((case/"DedicatedServer.dll").read_bytes()).hexdigest(),
                 backend=env.get("FBT_BACKEND"), quit_active=args.quit_active, script=args.script,
                 vanilla_seconds=args.vanilla_seconds, quit_delay=args.quit_delay)

    def send(commands):
        try:
            os.write(input_side, (commands + "\n").encode())
        except OSError as error:
            errors.append(f"server input closed ({error})")
            return

        if commands in ("endround", "quit"):
            shutdown.append(commands)

    with (destination/"server.log").open("xb") as log, (destination/"process.csv").open("x") as samples:
        rows = csv.writer(samples)
        rows.writerow(["s", "cpu", "rss_kib", "cpu_time"])
        input_side, child = pty.openpty()
        try:
            server = subprocess.Popen(opts, env=env, cwd=case, stdout=child, stdin=child, stderr=child)
        except OSError:
            os.close(input_side)
            raise
        finally:
            os.close(child)
        stats["pid"] = server.pid
        print(f"{destination.name} pid {server.pid}", flush=True)
        start = time.monotonic()
        last_ps = start - 2
        while True:
            now = time.monotonic()
            running = server.poll() is None
            if running and now - last_ps >= 1:
                last_ps = now
                row = subprocess.run(["ps", "-p", str(server.pid), "-o", "%cpu=,rss=,time="],
                                     stdout=subprocess.PIPE, text=True).stdout.split()
                if len(row) == 3:
                    rows.writerow([round(now-start, 4), *row])
                    samples.flush()
                    if not forced and int(row[1]) > args.max_rss_mib * 1024:
                        errors.append(f"RSS exceeded {args.max_rss_mib} MiB")
                        forced = True

            if running and ending is None and quitting is None:
                if not forced and now - (ready if ready is not None else start) > (args.limit if ready is not None else 95):
                    errors.append("measurement timed out" if ready is not None else "startup timed out")
                    forced = True
                timed = args.mode == "vanilla" and args.vanilla_seconds and ready is not None and now - ready >= args.vanilla_seconds
                if timed:
                    finished = now
                if forced:
                    print(f"{destination.name} {errors[-1]}", flush=True)
                if forced or timed:
                    if ready is None or args.quit_active:
                        send("quit")
                        quitting = now
                    else:
                        send("endround")
                        ending = now

            if running and quit_at is not None and quitting is None and now >= quit_at:
                send("quit")
                quitting = now
            if running and not ended and ending is not None and quitting is None and now - ending > 40:
                errors.append("endround timed out")
                forced = True
                send("quit")
                quitting = now

            if running and quitting is not None and now - quitting > 40:
                errors.append("quit timed out, sent terminate")
                forced = True
                server.terminate()
                break

            if not select.select([input_side], [], [], 0.2 if running else 0)[0]:
                if not running:
                    break
                continue

            try:
                chunk = os.read(input_side, 65536)
            except OSError:
                break

            if not chunk:
                break

            log.write(chunk)
            log.flush()
            buffer += chunk
            while b"\n" in buffer:
                line, buffer = buffer.split(b"\n", 1)
                line = line.decode(errors="replace").strip()
                if "Server started" in line and not issued and not forced and running:
                    issued = True
                    commands = f"gamemode sandbox\nsub Azimuth\nseed {args.seed}\nbotcount {args.bodies}"
                    if args.mode in ("on", "off"):
                        commands += "\nfbt bind auto" if args.script == "autobind" else "\nfbt auto on"
                    elif args.mode == "zero":
                        commands += "\nfbt auto off"
                    send(commands + "\nstart")

                if "Round started." in line and ready is None:
                    ready = time.monotonic()
                    if args.mode == "off" and not forced and running:
                        send("fbt learning off")

                if "Level seed: " in line:
                    stats["observed_seed"] = line.split("Level seed: ")[1]

                if "now has a fly brain" in line:
                    spoken += 1

                if "Running slowly (" in line:
                    warnings.append([time.monotonic() - (ready or start), line])

                if line.startswith("FBT measurement sealed ") and seal is None:
                    seal = line.removeprefix("FBT measurement sealed ")
                    finished = time.monotonic()
                    if running and ending is None and quitting is None:
                        if args.quit_active:
                            send("quit")
                            quitting = finished
                        else:
                            send("endround")
                            ending = finished

                if line in ("Ending the round...", "Round ended."):
                    if ending is None:
                        ending = time.monotonic()
                        if args.quit_active and args.mode != "vanilla" and quitting is None:
                            errors.append("round ended before active quit")
                    if args.mode == "vanilla":
                        finished = ending
                    ended = line == "Round ended."
                    if running and ended and quitting is None:
                        if args.quit_delay:
                            quit_at = time.monotonic() + args.quit_delay
                        else:
                            send("quit")
                            quitting = time.monotonic()

    os.close(input_side)
    try:
        code = server.wait(timeout=15)
    except subprocess.TimeoutExpired:
        errors.append("server exit timed out, sent kill")
        server.kill()
        code = server.wait()
        forced = True

    if code:
        reason = f" ({signal.strsignal(-code)})" if code < 0 else ""
        errors.append(f"server exit {code}{reason}")
    if ready is None:
        errors.append("round did not start")
    if stats.get("observed_seed") != args.seed:
        errors.append("level seed missing or mismatched")
    if args.mode != "vanilla" and not measured(path, seal, args):
        errors.append(f"incomplete measurement ({seal or 'no seal'})")
    if not ended and not args.quit_active:
        errors.append("round did not end")
    if quitting is None:
        errors.append("server stopped before quit")
    if args.capture and not (destination / "input.bin").is_file():
        errors.append("missing capture")

    stats.update(exit=code, forced=forced, elapsed=None if ready is None or finished is None else finished-ready,
                 warnings=warnings, binding_lines=spoken, measurement=seal, round_ended=ended, shutdown=shutdown, errors=errors)
    (destination/"run.json").write_text(json.dumps(stats, indent=2))
    print(f"{destination.name} bound {spoken}, elapsed {stats['elapsed']}, warnings {len(warnings)}, exit {code}", flush=True)
    if errors:
        raise RuntimeError(f"{destination}: {', '.join(errors)}")


def parser():
    p = argparse.ArgumentParser()
    p.add_argument("destination", type=Path)
    p.add_argument("--template", type=Path, required=True)
    p.add_argument("--harness", type=Path)
    p.add_argument("--package", type=Path)
    p.add_argument("--overlay", type=Path)
    p.add_argument("--mode", choices=["vanilla", "timer", "zero", "off", "on"], required=True)
    p.add_argument("--bodies", type=int, default=5)
    p.add_argument("--port", type=int, default=27705)
    p.add_argument("--warm", type=int, default=600)
    p.add_argument("--ticks", type=int, default=3600)
    p.add_argument("--limit", type=int, default=180)
    p.add_argument("--vanilla-seconds", type=int, default=0)
    p.add_argument("--quit-delay", type=int, default=0)
    p.add_argument("--max-rss-mib", type=int, default=6200)
    p.add_argument("--seed", default="OhihFS9g")
    p.add_argument("--saves", default="periodic")
    p.add_argument("--script", default="ambient")
    p.add_argument("--capture", action="store_true")
    p.add_argument("--quit-active", action="store_true")
    p.add_argument("--backend", choices=["cpu", "auto", "metal", "hip"])
    return p


if __name__ == "__main__":
    options = parser().parse_args()
    run(options.destination.resolve(), options)
