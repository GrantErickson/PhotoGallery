# Makes src/PhotoGallery.Core/Similarity/PhotoQuality.bin from LAION's improved aesthetic predictor (Apache 2.0):
#   https://github.com/christophschuhmann/improved-aesthetic-predictor
#   sac+logos+ava1-l14-linearMSE.pth, sha256 21dd590f3ccdc646f0d53120778b296013b096a035a2718c9cb0d511bff0f1e0
#
#   python -I tools/photo-quality-weights.py <sac+logos+ava1-l14-linearMSE.pth> src/PhotoGallery.Core/Similarity/PhotoQuality.bin
#
# The predictor takes a unit-length CLIP ViT-L/14 image embedding through five Linear layers with no activations between
# them (its ReLUs are commented out; dropout does nothing when predicting), so the layers multiply out into one weight a
# dimension and a bias. Written as 768 little-endian floats and then the bias. Checked against the five layers on random
# embeddings before writing.
#
# Plain Python: no torch or numpy. The checkpoint (a zip of a pickle and raw tensors) is read with an unpickler that
# accepts only what a state dict of float tensors needs, so nothing in the file can run code.
import io
import math
import pickle
import random
import struct
import sys
import zipfile

checkpoint, output = sys.argv[1], sys.argv[2]
archive = zipfile.ZipFile(checkpoint)
prefix = archive.namelist()[0].split("/")[0]


class Storage:
    def __init__(self, key):
        self.key = key


def rebuild_tensor(storage, offset, size, stride, *_):
    raw = archive.read(f"{prefix}/data/{storage.key}")
    values = struct.unpack(f"<{len(raw) // 4}f", raw)
    count, contiguous = 1, []
    for s in reversed(size):
        contiguous.insert(0, count)
        count *= s
    if list(stride) != contiguous:
        raise ValueError(f"not contiguous: {size} {stride}")
    return tuple(size), values[offset:offset + count]


class StateDictOnly(pickle.Unpickler):
    def find_class(self, module, name):
        if (module, name) == ("collections", "OrderedDict"):
            import collections
            return collections.OrderedDict
        if (module, name) == ("torch._utils", "_rebuild_tensor_v2"):
            return rebuild_tensor
        if (module, name) == ("torch", "FloatStorage"):
            return "float"
        raise pickle.UnpicklingError(f"refused {module}.{name}")

    def persistent_load(self, pid):
        if pid[0] != "storage" or pid[1] != "float":
            raise pickle.UnpicklingError(f"refused storage {pid}")
        return Storage(pid[2])


state = StateDictOnly(io.BytesIO(archive.read(f"{prefix}/data.pkl"))).load()
layers = [(state[f"layers.{i}.weight"], state[f"layers.{i}.bias"]) for i in (0, 2, 4, 6, 7)]
assert layers[0][0][0] == (1024, 768) and layers[-1][0][0] == (1, 16)

# From the last layer back: v = W5·W4·W3·W2·W1 (a row), bias = b5 + W5·b4 + W5·W4·b3 + …
(_, last), (_, last_bias) = layers[-1]
v, bias = list(last), last_bias[0]
for ((rows, cols), w), (_, b) in reversed(layers[:-1]):
    bias += sum(v[r] * b[r] for r in range(rows))
    folded = [0.0] * cols
    for r in range(rows):
        base = r * cols
        for c in range(cols):
            folded[c] += v[r] * w[base + c]
    v = folded


def layered(x):
    for ((rows, cols), w), (_, b) in layers:
        x = [b[r] + sum(w[r * cols + c] * x[c] for c in range(cols)) for r in range(rows)]
    return x[0]


random.seed(1)
for _ in range(3):
    x = [random.gauss(0, 1) for _ in range(768)]
    norm = math.sqrt(sum(a * a for a in x))
    x = [a / norm for a in x]
    folded_score = bias + sum(a * b for a, b in zip(v, x))
    if abs(layered(x) - folded_score) > 1e-4:
        raise ValueError(f"folded {folded_score} != layered {layered(x)}")

with open(output, "wb") as f:
    f.write(struct.pack("<768f", *v))
    f.write(struct.pack("<f", bias))
print(f"{output}: 768 weights (length {math.sqrt(sum(a * a for a in v)):.3f}), bias {bias:.4f}")
