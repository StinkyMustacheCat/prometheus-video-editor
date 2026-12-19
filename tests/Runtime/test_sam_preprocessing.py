"""Deterministic parity for SAM's memory-saving image preparation."""
import sys
import unittest
from pathlib import Path

try:
    import numpy as np
except ImportError:
    np = None

if np is not None:
    sys.path.insert(0, str(Path(__file__).resolve().parents[2] /
                           "src/Prometheus.Client/Runtime"))
    from sam2_onnx import OnnxImagePredictor, resize_axis


def reference_axis(pixels, size, axis):
    length = pixels.shape[axis]
    if length == size:
        return pixels
    positions = (np.arange(size, dtype=np.float32) + .5) * (length / size) - .5
    indices = np.floor(positions).astype(np.intp)
    shape = [1] * pixels.ndim
    shape[axis] = size
    weights = (positions - indices.astype(np.float32)).reshape(shape)
    first = np.take(pixels, np.clip(indices, 0, length - 1), axis=axis)
    second = np.take(pixels, np.clip(indices + 1, 0, length - 1), axis=axis)
    return first + (second - first) * weights


@unittest.skipIf(np is None, "Requires the bundled SAM NumPy runtime")
class SamPreprocessingTests(unittest.TestCase):
    def test_resize_preserves_float32_and_other_dtypes(self):
        rng = np.random.default_rng(27)
        for dtype in (np.float32, np.float64, np.float16, np.uint8):
            pixels = rng.integers(0, 255, (25, 19, 3)).astype(dtype)
            for size, axis in ((57, 0), (8, 1), (25, 0)):
                expected = reference_axis(pixels, size, axis)
                actual = resize_axis(pixels, size, axis)
                self.assertEqual(expected.dtype, actual.dtype)
                self.assertTrue(np.array_equal(expected, actual))

    def test_encoder_tensor_is_identical_to_reference(self):
        rgb = np.random.default_rng(12).integers(0, 256, (179, 301, 3), dtype=np.uint8)
        pixels = reference_axis(reference_axis(rgb.astype(np.float32) / 255, 1024, 1), 1024, 0)
        pixels = (pixels - np.array([.485, .456, .406], np.float32)) / np.array([.229, .224, .225], np.float32)
        expected = np.ascontiguousarray(pixels.transpose(2, 0, 1)[None, ...])

        class Encoder:
            def run(self, names, inputs):
                self.tensor = inputs["pixel_values"]
                return []

        predictor = object.__new__(OnnxImagePredictor)
        predictor.encoder = Encoder()
        predictor.set_image(rgb)
        self.assertTrue(np.array_equal(expected, predictor.encoder.tensor))


if __name__ == "__main__":
    unittest.main()
