from array import array
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
from unittest import TestCase, main
from unittest.mock import Mock, patch
import wave

from fastapi import HTTPException

import app


def _write_recording(path: Path) -> None:
    """One second in stereo with 48 kHz, half as loud as possible on the left channel."""
    path.parent.mkdir(parents=True)
    with wave.open(str(path), "wb") as target:
        target.setnchannels(2)
        target.setsampwidth(2)
        target.setframerate(48000)
        target.writeframes(array("h", [16384, 0] * 48000).tobytes())


class TranscriptionUploadTests(TestCase):
    def test_transcription_reads_the_same_lowercase_upload_directory_as_gateway(self):
        with TemporaryDirectory(prefix="missum-transcription-") as temporary:
            root = Path(temporary)
            upload_id = "upload-" + "a" * 32
            payload = root / "uploads" / upload_id / "payload.bin"
            _write_recording(payload)
            model = Mock()
            model.transcribe.return_value = (
                [SimpleNamespace(start=0.0, end=1.0, text=" Apfel ")],
                SimpleNamespace(language="de", language_probability=0.99),
            )
            with patch.object(app, "DATA_ROOT", root), \
                 patch.object(app.models, "load_stt", return_value=model), \
                 patch.object(app, "_acquire_process_slots", return_value=["fixture"]), \
                 patch.object(app, "_release_process_slots") as release:
                result = app.transcribe(app.TranscriptionRequest(uploadId=upload_id, language="de"))

            self.assertEqual("Apfel", result["text"])
            self.assertEqual("whisper-large-v3", result["provider"])
            recording = model.transcribe.call_args.args[0]
            self.assertEqual(("float32", (16000,)), (str(recording.dtype), recording.shape))
            self.assertTrue(0.2 < float(recording[8000]) < 0.4, "Both channels are mixed into one.")
            release.assert_called_once_with(["fixture"])

    def test_a_file_without_sound_says_so_and_does_not_load_a_model(self):
        with TemporaryDirectory(prefix="missum-transcription-") as temporary:
            silent = Path(temporary) / "payload.bin"
            silent.write_bytes(b"not a recording")
            with patch.object(app.models, "load_stt") as load, self.assertRaises(HTTPException) as failure:
                app._transcribe_file(silent, None)
            self.assertEqual((422, "speech.no_sound"), (failure.exception.status_code, failure.exception.detail["errorCode"]))
            load.assert_not_called()

    def test_missing_upload_does_not_load_a_model_and_releases_slots(self):
        with TemporaryDirectory(prefix="missum-transcription-") as temporary:
            root = Path(temporary)
            (root / "uploads").mkdir()
            with patch.object(app, "DATA_ROOT", root), \
                 patch.object(app.models, "load_stt") as load, \
                 patch.object(app, "_acquire_process_slots", return_value=["fixture"]), \
                 patch.object(app, "_release_process_slots") as release:
                with self.assertRaises(FileNotFoundError):
                    app.transcribe(app.TranscriptionRequest(uploadId="upload-" + "b" * 32, language="de"))
            load.assert_not_called()
            release.assert_called_once_with(["fixture"])


if __name__ == "__main__":
    main()
