import unittest

import numpy as np

import mix_voice


def style(value: float) -> dict:
    return {
        "style_ttl": {"data": np.full((1, 2, 3), value).tolist(), "dims": [1, 2, 3], "type": "float32"},
        "style_dp": {"data": np.full((1, 2, 2), -value).tolist(), "dims": [1, 2, 2], "type": "float32"},
        "metadata": {"source_file": "x.wav"},
    }


class MixVoiceTests(unittest.TestCase):
    def test_weights_are_normalised_and_the_layout_is_kept(self):
        mixed = mix_voice.mix({"A": style(1.0), "B": style(3.0)}, {"A": 3, "B": 1})
        self.assertTrue(np.allclose(mixed["style_ttl"]["data"], 1.5))
        self.assertTrue(np.allclose(mixed["style_dp"]["data"], -1.5))
        self.assertEqual([1, 2, 3], mixed["style_ttl"]["dims"])
        self.assertEqual({"A": 0.75, "B": 0.25}, mixed["metadata"]["mix"])

    def test_bad_weights_and_shapes_are_refused(self):
        with self.assertRaises(ValueError):
            mix_voice.mix({"A": style(1.0)}, {"A": 0})
        other = style(1.0)
        other["style_ttl"]["data"] = [[[1.0]]]
        with self.assertRaises(ValueError):
            mix_voice.mix({"A": style(1.0), "B": other}, {"A": 1, "B": 1})


if __name__ == "__main__":
    unittest.main()
