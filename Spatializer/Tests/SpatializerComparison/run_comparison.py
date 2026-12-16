"""Stage isolated Unity projects, run Players, and export their comparison data."""

import argparse
import hashlib
import io
import json
from datetime import datetime, timezone
from pathlib import Path, PurePosixPath
import re
import shutil
import subprocess
import tarfile
import urllib.request
import zipfile

from analyze_comparison import FEATURES, analyze, feature_cases


HERE = Path(__file__).resolve().parent
PROJECT = HERE.parents[1]
WORK = HERE / ".work"
PRODUCTION_DLL = PROJECT / "Assets/Plugins/x86_64/AudioPluginDemo.dll"
SDK_REV = "bc7893edbba4c8a592777e590e34f21a11d762b4"
SDK_URL = f"https://raw.githubusercontent.com/Unity-Technologies/NativeAudioPlugins/{SDK_REV}/Assets/Plugins/x86_64/AudioPluginDemo.dll"
STEAM_URL = "https://github.com/ValveSoftware/steam-audio/releases/download/v4.8.1/steamaudio_unity_4.8.1.zip"
VENDOR_HASH = {
    SDK_URL: "1eedf2f584d563daa54ac64ea60f65e1863994fbdce7bc9e229d4e79c4de26c8",
    STEAM_URL: "9b7e3689561670e6b4b8e0c579a2d951bb4a0589f7d46c23bc9df923d62940f0",
}
PLUGIN = {"current": "Demo Spatializer", "unity-sdk": "Demo Spatializer", "steam": "Steam Audio Spatializer"}


def sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def dependency(path, url, download):
    default_file = path is None
    if default_file:
        path = WORK / "dependencies" / url.rsplit("/", 1)[1]
        if not path.exists() and download:
            path.parent.mkdir(parents=True, exist_ok=True)
            temporary = path.with_suffix(path.suffix + ".part")
            with urllib.request.urlopen(url, timeout=90) as source, temporary.open("wb") as target:
                shutil.copyfileobj(source, target)
            if sha256(temporary) != VENDOR_HASH[url]:
                raise ValueError(f"Downloaded dependency did not match the pinned SHA-256: {url}.")
            temporary.replace(path)
    if not path.is_file():
        raise ValueError(f"Required dependency not found: {path}. Supply the local file or use --download.")
    if default_file and sha256(path) != VENDOR_HASH[url]:
        raise ValueError(f"Cached dependency did not match the pinned SHA-256: {path}.")
    return path


def import_steam_package(path, project):
    if path.suffix.lower() == ".zip":
        with zipfile.ZipFile(path) as archive:
            packages = [name for name in archive.namelist() if PurePosixPath(name).name == "SteamAudio.unitypackage"]
            if len(packages) != 1:
                raise ValueError("Expected exactly one SteamAudio.unitypackage in the Valve archive.")
            payload = archive.read(packages[0])
    else:
        payload = path.read_bytes()

    # Unity packages store a pathname, asset, and .meta under each asset GUID.
    # Write only regular files under Assets, preserving the Unity importer metadata.
    with tarfile.open(fileobj=io.BytesIO(payload), mode="r:gz") as archive:
        files = {entry.name.removeprefix("./"): entry for entry in archive if entry.isfile()}
        for key, entry in files.items():
            if not key.endswith("/pathname"):
                continue
            with archive.extractfile(entry) as stream:
                name = stream.read().decode("utf-8").strip("\0\r\n")
            relative = PurePosixPath(name)
            if not relative.parts or relative.parts[0] != "Assets" or ".." in relative.parts or "\\" in name or ":" in name:
                raise ValueError(f"Unexpected asset path in Steam Audio package: {name!r}")
            base = key.removesuffix("pathname")
            for source, suffix in (("asset", ""), ("asset.meta", ".meta")):
                if base + source in files:
                    target = project.joinpath(*relative.parts).with_name(relative.name + suffix)
                    target.parent.mkdir(parents=True, exist_ok=True)
                    with archive.extractfile(files[base + source]) as stream, target.open("xb") as output:
                        shutil.copyfileobj(stream, output)


def stage(project, renderer, buffer_size, source):
    (project / "ProjectSettings").mkdir(parents=True)
    (project / "Packages").mkdir()
    shutil.copytree(HERE / "Unity", project / "Assets/ComparisonHarness")
    shutil.copy2(PROJECT / "ProjectSettings/ProjectVersion.txt", project / "ProjectSettings")
    settings = (PROJECT / "ProjectSettings/AudioManager.asset").read_text(encoding="utf-8")
    for key, value in {
        "m_SampleRate": 48000,
        "Default Speaker Mode": 2,
        "m_DSPBufferSize": buffer_size,
        "m_RequestedDSPBufferSize": buffer_size,
        "m_RealVoiceCount": 32,
        "m_EnableOutputSuspension": 0,
        "m_DisableAudio": 0,
        "m_SpatializerPlugin": PLUGIN[renderer],
        "m_AmbisonicDecoderPlugin": "",
    }.items():
        pattern = rf"^(  {re.escape(key)}:).*$"
        settings, count = re.subn(pattern, lambda match: f"{match[1]} {value}".rstrip(), settings, flags=re.M)
        if count != 1:
            raise ValueError(f"Expected one AudioManager setting for {key}, found {count}.")
    (project / "ProjectSettings/AudioManager.asset").write_text(settings, encoding="utf-8")
    modules = ("audio", "imgui", "jsonserialize", "physics", "terrain", "terrainphysics", "ui",
               "unitywebrequest", "unitywebrequestaudio")
    manifest = {"dependencies": {f"com.unity.modules.{name}": "1.0.0" for name in modules}}
    (project / "Packages/manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")

    if renderer == "steam":
        import_steam_package(source, project)
    else:
        plugin = project / PRODUCTION_DLL.relative_to(PROJECT)
        plugin.parent.mkdir(parents=True)
        shutil.copy2(source, plugin)
        shutil.copy2(PRODUCTION_DLL.with_suffix(".dll.meta"), plugin.with_suffix(".dll.meta"))


def unity_process(command, log, timeout):
    print(f"[{datetime.now().strftime('%H:%M:%S')}] {log.parent.name}/{log.name}", flush=True)
    subprocess.run([str(arg) for arg in command] + ["-logFile", str(log)], check=True, timeout=timeout)


def run_player(exe, output, renderer, buffer_size, mode, *args):
    output.mkdir(parents=True)
    log = output / "player.log"
    unity_process([exe, "-batchmode", "-nographics", "-comparisonMode", mode,
                   "-comparisonPlugin", PLUGIN[renderer], "-comparisonBuffer", buffer_size,
                   "-comparisonOutput", output, *args], log, 120)
    if not (output / "complete.txt").is_file():
        raise RuntimeError(f"Player exited without completing the benchmark. See {log}.")
    if re.search(r"^[\w.]*Exception:", log.read_text(encoding="utf-8", errors="replace"), flags=re.M):
        raise RuntimeError(f"Player logged a runtime exception. See {log}.")


def compile_for_prebuilt(editor, template, exe, renderer):
    """Recompile only the comparison scripts in an existing test Player copy."""
    data = template / "Comparison_Data"
    if not (template / "Comparison.exe").is_file() or not (data / "Managed/Assembly-CSharp.dll").is_file():
        raise ValueError(f"Expected an existing Mono comparison Player in {template}.")
    if renderer == "current":
        dlls = list((data / "Plugins").rglob(PRODUCTION_DLL.name))
        if len(dlls) != 1 or sha256(dlls[0]) != sha256(PRODUCTION_DLL):
            raise ValueError("The cached current Player DLL differs from the project's current DLL.")
    elif not (data / "Managed/SteamAudioUnity.dll").is_file():
        raise ValueError("The cached Steam Player does not contain Steam Audio Unity integration.")
    shutil.copytree(template, exe.parent)
    managed = exe.parent / "Comparison_Data/Managed"
    script_dll = managed / "Assembly-CSharp.dll"
    references = [f"-r:{dll}" for dll in managed.glob("*.dll") if dll != script_dll]
    subprocess.run([str(editor.parent / "Data/NetCoreRuntime/dotnet.exe"),
                    str(editor.parent / "Data/DotNetSdkRoslyn/csc.dll"), "-nologo", "-target:library", "-nostdlib",
                    "-langversion:9", "-define:ENABLE_PROFILER,DEVELOPMENT_BUILD,UNITY_STANDALONE_WIN",
                    f"-out:{script_dll}", *references, *(str(cs) for cs in (HERE / "Unity").glob("*.cs"))],
                   check=True, timeout=90)


def run_features(exe, config, renderer, buffer_size, counts, repeats, features=FEATURES):
    for feature in features:
        run_player(exe, config / "features" / feature / "signal", renderer, buffer_size, "feature-signal",
                   "-comparisonFeature", feature)
    counts = list(counts)
    for repeat in range(1, repeats + 1):
        order = features if repeat % 2 else tuple(reversed(features))
        for count in counts:
            for moving in (False, True):
                scenario = f"{count:02d}_{'moving' if moving else 'static'}_{repeat:02d}"
                for feature in order:
                    output = config / "features" / feature / "cpu" / scenario
                    run_player(exe, output, renderer, buffer_size, "feature-cpu", "-comparisonFeature", feature,
                               "-comparisonVoices", count, "-comparisonMoving", str(moving))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--unity", type=Path, required=True, help="Path to the project's Unity.exe version")
    parser.add_argument("--renderer", nargs="+", choices=PLUGIN)
    parser.add_argument("--buffer", type=int, nargs="+", choices=(256, 1024), default=[1024])
    parser.add_argument("--mode", choices=("all", "signal", "cpu", "features", "combined"), default="all")
    parser.add_argument("--cpu-repeats", type=int, default=3)
    parser.add_argument("--cpu-voices", type=int, nargs="+", choices=(1, 8, 16, 32))
    parser.add_argument("--sdk-dll", type=Path, help="Official Unity Native Audio Plugin SDK Win64 DLL")
    parser.add_argument("--steam-package", type=Path, help="Official Valve ZIP or SteamAudio.unitypackage")
    parser.add_argument("--download", action="store_true", help="Fetch missing default vendor files to .work/dependencies")
    parser.add_argument("--prebuilt", type=Path, help="Existing comparison build run directory under .work (features or combined mode)")
    args = parser.parse_args()
    if not args.unity.is_file() or args.cpu_repeats < 1:
        parser.error("Provide a valid Unity.exe path and at least one CPU repetition.")
    feature_mode = args.mode in ("features", "combined")
    if args.renderer is None:
        args.renderer = ["current", "steam"] if feature_mode else list(PLUGIN)
    if args.cpu_voices is None:
        args.cpu_voices = [32] if args.mode == "combined" else [1, 8, 16, 32]
    if feature_mode and "unity-sdk" in args.renderer:
        parser.error("The unmodified Unity SDK HRTF sample has no equivalent feature toggles.")
    if args.prebuilt and (not feature_mode or not args.prebuilt.is_dir()):
        parser.error("--prebuilt needs a directory of existing test builds and is available in features and combined modes.")

    sources = {"current": PRODUCTION_DLL}
    if "unity-sdk" in args.renderer:
        sources["unity-sdk"] = dependency(args.sdk_dll, SDK_URL, args.download)
        if sha256(sources["unity-sdk"]) == sha256(PRODUCTION_DLL):
            parser.error("The Unity SDK input is byte-identical to the current project's DLL.")
    if "steam" in args.renderer:
        sources["steam"] = dependency(args.steam_package, STEAM_URL, args.download)
    run_id = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%S%fZ")
    results = HERE / "Results" / run_id
    results.mkdir(parents=True)
    metadata = {
        "unity_editor": str(args.unity.resolve()), "renderers": args.renderer, "buffers": args.buffer,
        "mode": args.mode, "cpu_repeats": args.cpu_repeats, "cpu_voices": args.cpu_voices,
        "inputs": {renderer: {"filename": sources[renderer].name, "sha256": sha256(sources[renderer])}
                   for renderer in args.renderer},
        "default_steam_release": "4.8.1", "default_unity_sdk_revision": SDK_REV,
        "profile_export": not args.prebuilt,
    }
    (results / "run.json").write_text(json.dumps(metadata, indent=2) + "\n", encoding="utf-8")

    for buffer_size in dict.fromkeys(args.buffer):
        for renderer in dict.fromkeys(args.renderer):
            config = results / f"{buffer_size}" / renderer
            config.mkdir(parents=True)
            build = WORK / run_id / f"{buffer_size}" / renderer
            project = build / "Project"
            exe = build / "Player/Comparison.exe"
            editor_path = args.unity.resolve()
            editor = [editor_path, "-batchmode", "-nographics", "-projectPath", project,
                      "-buildTarget", "Win64", "-quit"]
            if args.prebuilt:
                compile_for_prebuilt(editor_path, args.prebuilt / str(buffer_size) / renderer / "Player", exe, renderer)
            else:
                stage(project, renderer, buffer_size, sources[renderer])
                unity_process([*editor, "-executeMethod", "ComparisonEditor.Build", "-comparisonExe", exe],
                              config / "build.log", 600)
            if not exe.is_file():
                raise RuntimeError(f"No comparison Player was built. See {config / 'build.log'}.")

            if feature_mode:
                run_features(exe, config, renderer, buffer_size, dict.fromkeys(args.cpu_voices),
                             args.cpu_repeats, feature_cases(args.mode, renderer))
                if not args.prebuilt:
                    unity_process([*editor, "-executeMethod", "ComparisonEditor.ExportProfiles", "-comparisonOutput", config / "features"],
                                  config / "profiler_export.log", 240)
                continue

            if args.mode != "cpu":
                run_player(exe, config / "signal", renderer, buffer_size, "signal")
            if args.mode != "signal":
                cases = [(count, moving) for count in dict.fromkeys(args.cpu_voices) for moving in (False, True)]
                for repeat in range(1, args.cpu_repeats + 1):
                    for count, moving in cases if repeat % 2 else reversed(cases):
                        scenario = f"{count:02d}_{'moving' if moving else 'static'}_{repeat:02d}"
                        run_player(exe, config / "cpu" / scenario, renderer, buffer_size, "cpu",
                                   "-comparisonVoices", count, "-comparisonMoving", str(moving))
                unity_process([*editor, "-executeMethod", "ComparisonEditor.ExportProfiles", "-comparisonOutput", config / "cpu"],
                              config / "profiler_export.log", 180)

    analyze(results)
    print(f"Results: {results}")


if __name__ == "__main__":
    main()
