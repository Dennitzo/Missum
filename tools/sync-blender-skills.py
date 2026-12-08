"""Übernimmt eine geprüfte Version von EL4CTEO/blender-skills in die Blender-Laufzeit von Missum.

Aufruf (System-Python, kein bpy):
  python tools/sync-blender-skills.py <entpacktes Release-Verzeichnis> --version 1.4.3

Das Release-Archiv vorher selbst herunterladen und prüfen, zum Beispiel
https://codeload.github.com/EL4CTEO/blender-skills/tar.gz/refs/tags/v1.4.3, in ein eigenes leeres
Verzeichnis entpacken und dessen Wurzel (mit skills/ und LICENSE) übergeben. Das Skript lädt nichts
herunter und führt nichts aus; es kopiert nur Text- und Python-Dateien nach
extensions/blender/runtime/skills und schreibt UPSTREAM.md mit Herkunft und Prüfsummen.

Ausgelassen werden der Host-Starter run_in_blender.py (startet Prozesse) und Medien. batch_process.py
wird kopiert, aber die Brücke führt ihn nicht aus (öffnet und leert Dateien).
"""
import argparse
import hashlib
import shutil
import sys
from datetime import date
from pathlib import Path

SKIPPED_FILES = {"run_in_blender.py"}
COPIED_SUFFIXES = {".md", ".py", ".toml", ".json"}


def main():
    parser = argparse.ArgumentParser(description=__doc__.strip().splitlines()[0])
    parser.add_argument("source", type=Path, help="Wurzel des entpackten Releases")
    parser.add_argument("--version", required=True, help="Release-Version, z. B. 1.4.3")
    arguments = parser.parse_args()

    source = arguments.source.resolve()
    skills = source / "skills"
    license_file = source / "LICENSE"
    if not skills.is_dir() or not license_file.is_file():
        sys.exit(f"{source} enthält kein skills/ mit LICENSE.")
    repository = Path(__file__).resolve().parents[1]
    target = repository / "extensions" / "blender" / "runtime" / "skills"
    if target.exists():
        shutil.rmtree(target)
    target.mkdir(parents=True)

    copied = []
    for path in sorted(skills.rglob("*")):
        if not path.is_file() or path.name in SKIPPED_FILES or path.suffix.lower() not in COPIED_SUFFIXES:
            continue
        if "__pycache__" in path.parts:
            continue
        relative = path.relative_to(skills)
        destination = target / relative
        destination.parent.mkdir(parents=True, exist_ok=True)
        # Zeilenenden vereinheitlichen, damit das signierte Paket auf jedem Rechner gleich ist.
        destination.write_bytes(path.read_bytes().replace(b"\r\n", b"\n"))
        copied.append(relative.as_posix())
    shutil.copyfile(license_file, target / "LICENSE")

    digest = hashlib.sha256()
    for relative in copied:
        digest.update(relative.encode("utf-8"))
        digest.update((target / relative).read_bytes())
    skill_names = sorted({Path(item).parts[0] for item in copied})
    (target / "UPSTREAM.md").write_text(
        "# Herkunft\n\n"
        f"- Quelle: https://github.com/EL4CTEO/blender-skills, Release v{arguments.version}\n"
        "- Lizenz: MIT (siehe LICENSE in diesem Ordner)\n"
        f"- Übernommen am: {date.today().isoformat()} mit tools/sync-blender-skills.py\n"
        f"- Skills: {len(skill_names)}, Dateien: {len(copied)}\n"
        f"- Inhalts-SHA-256: {digest.hexdigest()}\n"
        "- Ausgelassen: run_in_blender.py (Host-Starter), Medien\n"
        "- Nicht ausführbar über blender.skill: blender-pipeline-automation/batch_process.py\n\n"
        "Änderungen nur über eine neue geprüfte Version und dieses Skript, nie von Hand.\n",
        encoding="utf-8")
    print(f"{len(skill_names)} Skills, {len(copied)} Dateien nach {target}")


if __name__ == "__main__":
    main()
