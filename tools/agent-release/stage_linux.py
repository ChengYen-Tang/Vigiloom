"""Include verified distribution tools in both Linux installers and update archives."""
import json
import shutil
import sys
from pathlib import Path


def stage(native: Path, agent: Path, updater: Path) -> None:
    for root, program in ((agent, "Vigiloom.Agent"), (updater, "Vigiloom.Updater")):
        config = root / (program + ".runtimeconfig.json")
        runtime = json.loads(config.read_text(encoding="utf-8"))
        runtime["runtimeOptions"].setdefault("configProperties", {})["System.Globalization.AppLocalIcu"] = "70"
        for library in ("libicudata", "libicuuc", "libicui18n"):
            shutil.copyfile(native / "icu" / f"{library}.so.70", root / f"{library}.so.70")
        config.write_text(json.dumps(runtime, indent=2) + "\n", encoding="utf-8")
    shutil.copytree(native / "tools", agent / "tools", dirs_exist_ok=True)
    shutil.copytree(native / "notices", agent / "notices", dirs_exist_ok=True)
    shutil.copyfile(native / "notices/libicu70.txt", updater / "libicu70.txt")
    for tool in ("ss", "yara"):
        (agent / "tools" / tool).chmod(0o755)


if __name__ == "__main__":
    stage(*(Path(arg) for arg in sys.argv[1:]))
