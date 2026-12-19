"""Builds a Supertonic voice style as a weighted mix of preset voice styles.

The open Supertonic 3 package has no encoder that turns a recording into a voice style, so a voice of our own
is made from the presets: their style vectors are averaged with the given weights. Reads and writes only the
voice_styles folder of the model; nothing is loaded and nothing is sent anywhere.

    python mix_voice.py <supertonic-3 folder> Mei F2=0.65 F5=0.35
"""

import json
import re
import sys
from pathlib import Path

import numpy as np

NAME = re.compile(r"^[A-Za-z0-9_-]{1,40}$")
VECTORS = ("style_ttl", "style_dp")


def mix(styles: dict[str, dict], weights: dict[str, float]) -> dict:
    total = sum(weights.values())
    if not weights or total <= 0 or any(weight < 0 for weight in weights.values()):
        raise ValueError("weights must be positive")
    first = styles[next(iter(weights))]
    result = {key: dict(first[key]) for key in VECTORS}
    for key in VECTORS:
        blended = np.zeros_like(np.asarray(first[key]["data"], dtype=np.float64))
        for name, weight in weights.items():
            data = np.asarray(styles[name][key]["data"], dtype=np.float64)
            if data.shape != blended.shape:
                raise ValueError(f"{name}: {key} has another shape")
            blended += data * (weight / total)
        result[key]["data"] = blended.astype(np.float32).tolist()
    result["metadata"] = {
        "source": "weighted mix of Supertonic 3 preset voice styles",
        "mix": {name: round(weight / total, 4) for name, weight in weights.items()},
    }
    return result


def main(arguments: list[str]) -> int:
    if len(arguments) < 3:
        print(__doc__)
        return 2
    folder = Path(arguments[0]) / "voice_styles"
    name = arguments[1]
    weights = {}
    for part in arguments[2:]:
        preset, _, weight = part.partition("=")
        weights[preset] = float(weight)
    if not NAME.match(name) or not all(NAME.match(preset) for preset in weights):
        raise ValueError("voice names may only contain letters, digits, '-' and '_'")
    target = folder / f"{name}.json"
    if target.exists() and name in weights:
        raise ValueError("a voice cannot be mixed into itself")
    styles = {preset: json.loads((folder / f"{preset}.json").read_text(encoding="utf-8")) for preset in weights}
    target.write_text(json.dumps(mix(styles, weights)), encoding="utf-8")
    print(f"{target}: {weights}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
