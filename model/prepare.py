#!/usr/bin/env python3
"""Makes the files of both models: SigLIP 2 B/32 (Apache 2.0) and OpenAI's CLIP ViT-L/14 (MIT).

  prepare.py <folder>            Downloads the models and stores their weights in 8 bits.
  prepare.py <folder> resources  Also makes the files in Resources from objects.txt and the vocabulary of SigLIP 2.

Needs the packages in requirements.txt. The same versions give the same files; their hashes are in ModelStore.cs.
"""
import gzip
import hashlib
import pathlib
import re
import sys
import urllib.request

import numpy as np
import onnxruntime
from onnxruntime.quantization import QuantType, quantize_dynamic

import siglip2

URL = "https://clip-as-service.s3.us-east-2.amazonaws.com/models/onnx/ViT-L-14/"
REPOSITORY = pathlib.Path(__file__).resolve().parent.parent
PLUGIN = REPOSITORY / "src" / "Jellyfin.Plugin.Detectarr"

folder = pathlib.Path(sys.argv[1])
folder.mkdir(parents=True, exist_ok=True)
known = (PLUGIN / "Vision" / "ModelStore.cs").read_text()
targets = siglip2.make(folder)
for part in ("visual", "textual"):
    target = folder / f"vit-l-14-int8-{part}.onnx"
    if not target.exists():
        source = folder / f"{part}.onnx"
        if not source.exists():
            urllib.request.urlretrieve(URL + part + ".onnx", source)
        # Unsigned weights: signed ones overflow on processors without VNNI.
        quantize_dynamic(source, target, op_types_to_quantize=["MatMul", "Gemm"], per_channel=True, weight_type=QuantType.QUInt8)
    targets.append(target)

failed = False
for target in targets:
    digest = hashlib.sha256(target.read_bytes()).hexdigest()
    print(target.name, digest)
    failed |= digest not in known

if sys.argv[2:] == ["resources"]:
    # The tokenizer of CLIP, for plain lower-case text.
    merges = gzip.open(PLUGIN / "Resources" / "bpe_simple_vocab_16e6.txt.gz").read().decode().split("\n")[1:49152 - 256 - 2 + 1]
    printable = [*range(33, 127), *range(161, 173), *range(174, 256)]
    alphabet = [chr(b) for b in printable] + [chr(256 + i) for i in range(256 - len(printable))]
    vocabulary = alphabet + [c + "</w>" for c in alphabet] + ["".join(m.split()) for m in merges]
    ids = {token: i for i, token in enumerate(vocabulary)}
    ranks = {tuple(m.split()): i for i, m in enumerate(merges)}

    def encode(text):
        result = [49406]
        for word in re.findall(r"'s|[a-z]+|[^\sa-z]+", text):
            parts = [*word[:-1], word[-1] + "</w>"]
            while len(parts) > 1:
                best = min(zip(parts, parts[1:]), key=lambda pair: ranks.get(pair, 1 << 30))
                if best not in ranks:
                    break
                i = list(zip(parts, parts[1:])).index(best)
                parts[i:i + 2] = ["".join(best)]
            result += [ids[p] for p in parts]
        return result + [49407] + [0] * (75 - len(result) + 1)

    session = onnxruntime.InferenceSession(folder / "vit-l-14-int8-textual.onnx")
    names = [n for line in (REPOSITORY / "model" / "objects.txt").read_text().splitlines() for n in line.split(",")]
    texts = [f"a photo of {'an' if n[0] in 'aeiou' else 'a'} {n}" for n in names]
    rows = [session.run(None, {"input": np.array([encode(t)], np.int64)})[0][0] for t in texts]
    (PLUGIN / "Resources" / "objects.bin").write_bytes(np.array([r / np.linalg.norm(r) for r in rows]).astype("<f2").tobytes())
    print(len(rows), "objects")
    siglip2.make_vocabulary(folder, PLUGIN / "Resources" / "siglip_vocab.txt.gz")

sys.exit("A hash differs from the one in ModelStore.cs" if failed else 0)
