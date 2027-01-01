"""Turns Google's SigLIP 2 B/32 weights (Apache 2.0 licence) into two ONNX files with 8-bit weights."""
import gzip
import hashlib
import pathlib
import urllib.request

import numpy as np
import onnx
import torch
from onnx import helper, numpy_helper
from transformers import SiglipConfig, SiglipModel

WEIGHTS = "https://storage.googleapis.com/big_vision/siglip2/siglip2_b32_256.npz"
WEIGHTS_HASH = "695c33a58add54589cb8545334f328bf12fcbbffc1f3961563ab6084b609f77b"
TOKENIZER = "https://storage.googleapis.com/big_vision/gemma_tokenizer.model"
WIDTH = 768


def load(path):
    """Google publishes the weights for JAX, which names and orders them differently."""
    w = {k.removeprefix("params/"): torch.tensor(v) for k, v in np.load(path).items() if k.startswith("params/")}
    shape = dict(hidden_size=WIDTH, num_hidden_layers=12, num_attention_heads=12, intermediate_size=3072,
                 hidden_act="gelu_pytorch_tanh", layer_norm_eps=1e-6)
    config = SiglipConfig(
        text_config=dict(vocab_size=256000, max_position_embeddings=64, projection_size=WIDTH, **shape),
        vision_config=dict(image_size=256, patch_size=32, **shape))
    state = {"logit_scale": w["t"], "logit_bias": w["b"]}

    def norm(source, target, pick=lambda x: x):
        state[target + ".weight"], state[target + ".bias"] = pick(w[source + "/scale"]), pick(w[source + "/bias"])

    def dense(source, target, pick=lambda x: x, inputs=WIDTH):
        state[target + ".weight"] = pick(w[source + "/kernel"]).reshape(inputs, -1).T
        state[target + ".bias"] = pick(w[source + "/bias"]).reshape(-1)

    for source, target in (("img/Transformer/", "vision_model."), ("txt/Encoder_0/", "text_model.")):
        for i in range(12):
            block, layer, pick = source + "encoderblock/", f"{target}encoder.layers.{i}.", lambda x, i=i: x[i]
            norm(block + "LayerNorm_0", layer + "layer_norm1", pick)
            norm(block + "LayerNorm_1", layer + "layer_norm2", pick)
            dense(block + "MlpBlock_0/Dense_0", layer + "mlp.fc1", pick)
            dense(block + "MlpBlock_0/Dense_1", layer + "mlp.fc2", pick, 3072)
            for a, b in (("query", "q_proj"), ("key", "k_proj"), ("value", "v_proj"), ("out", "out_proj")):
                dense(f"{block}MultiHeadDotProductAttention_0/{a}", f"{layer}self_attn.{b}", pick)

    state["vision_model.embeddings.patch_embedding.weight"] = w["img/embedding/kernel"].permute(3, 2, 0, 1)
    state["vision_model.embeddings.patch_embedding.bias"] = w["img/embedding/bias"]
    state["vision_model.embeddings.position_embedding.weight"] = w["img/pos_embedding"][0]
    norm("img/Transformer/encoder_norm", "vision_model.post_layernorm")
    head, attention = "img/MAPHead_0/", "img/MAPHead_0/MultiHeadDotProductAttention_0/"
    parts = [attention + p for p in ("query", "key", "value")]
    state["vision_model.head.probe"] = w[head + "probe"]
    state["vision_model.head.attention.in_proj_weight"] = torch.cat([w[p + "/kernel"].reshape(WIDTH, WIDTH).T for p in parts])
    state["vision_model.head.attention.in_proj_bias"] = torch.cat([w[p + "/bias"].reshape(WIDTH) for p in parts])
    dense(attention + "out", "vision_model.head.attention.out_proj")
    norm(head + "LayerNorm_0", "vision_model.head.layernorm")
    dense(head + "MlpBlock_0/Dense_0", "vision_model.head.mlp.fc1")
    dense(head + "MlpBlock_0/Dense_1", "vision_model.head.mlp.fc2", inputs=3072)
    state["text_model.embeddings.token_embedding.weight"] = w["txt/Embed_0/embedding"]
    state["text_model.embeddings.position_embedding.weight"] = w["txt/pos_embedding"][0]
    norm("txt/Encoder_0/encoder_norm", "text_model.final_layer_norm")
    dense("txt/head", "text_model.head")

    with torch.device("meta"):
        model = SiglipModel(config)
    missing, unexpected = model.load_state_dict({k: v.contiguous() for k, v in state.items()}, strict=False, assign=True)
    assert not unexpected and all(k.endswith("position_ids") for k in missing), (missing, unexpected)
    for half in (model.text_model, model.vision_model):
        half.embeddings.position_ids = torch.arange(64)[None]
    return model.eval()


def shrink(source, target):
    """Stores large weights as 8-bit integers. Unlike usual quantization, the calculation stays in floating point."""
    model = onnx.load(source)
    graph = model.graph
    weights = {i.name: i for i in graph.initializer if len(i.dims) == 2 and np.prod(i.dims) > 100_000}
    nodes, unpacked = [], []
    for node in graph.node:
        name = next((x for x in node.input if x in weights), None)
        if name is None:
            nodes.append(node)
            continue
        weight = numpy_helper.to_array(weights[name])
        if node.op_type == "Gather":  # the vocabulary, with one scale per word; only the words in use are unpacked
            scale = (np.abs(weight).max(1, keepdims=True) / 127).astype(np.float32)
            scale[scale == 0] = 1
            packed = np.rint(weight / scale).astype(np.int8)
            out = node.output[0]
            nodes += [
                helper.make_node("Gather", [name + "_packed", node.input[1]], [out + "_packed"]),
                helper.make_node("Cast", [out + "_packed"], [out + "_float"], to=onnx.TensorProto.FLOAT),
                helper.make_node("Gather", [name + "_scale", node.input[1]], [out + "_scale"]),
                helper.make_node("Mul", [out + "_float", out + "_scale"], [out])]
            added = [numpy_helper.from_array(packed, name + "_packed"), numpy_helper.from_array(scale, name + "_scale")]
        elif node.op_type in ("MatMul", "Gemm"):  # one scale per output
            axis = 0 if any(a.name == "transB" and a.i for a in node.attribute) else 1
            scale = (np.abs(weight).max(1 - axis) / 127).astype(np.float32)
            packed = np.rint(weight / np.expand_dims(scale, 1 - axis)).astype(np.int8)
            unpacked.append(helper.make_node("DequantizeLinear", [name + "_packed", name + "_scale"], [name], axis=axis))
            nodes.append(node)
            added = [numpy_helper.from_array(packed, name + "_packed"), numpy_helper.from_array(scale, name + "_scale")]
        else:
            nodes.append(node)
            continue
        graph.initializer.remove(weights.pop(name))
        graph.initializer.extend(added)
    del graph.node[:]
    graph.node.extend(unpacked + nodes)
    model.producer_name, model.producer_version = "detectarr", ""
    onnx.checker.check_model(model)
    onnx.save(model, target)


class Half(torch.nn.Module):
    def __init__(self, model, argument):
        super().__init__()
        self.model, self.argument = model, argument

    def forward(self, x):
        return self.model(**{self.argument: x}).pooler_output


def make(folder: pathlib.Path):
    targets = {part: folder / f"siglip2-b-32-256-int8-{part}.onnx" for part in ("visual", "textual")}
    if all(t.exists() for t in targets.values()):
        return list(targets.values())
    weights = folder / "siglip2_b32_256.npz"
    if not weights.exists():
        urllib.request.urlretrieve(WEIGHTS, weights)
    with weights.open("rb") as file:
        assert hashlib.file_digest(file, "sha256").hexdigest() == WEIGHTS_HASH, "The weights have changed"
    model = load(weights)
    for part, half, example in (
            ("visual", Half(model.vision_model, "pixel_values"), torch.zeros(2, 3, 256, 256)),
            ("textual", Half(model.text_model, "input_ids"), torch.zeros(2, 64, dtype=torch.long))):
        full = folder / f"siglip2-{part}.onnx"
        with torch.no_grad():
            torch.onnx.export(half, (example,), full, input_names=["input"], output_names=["output"],
                              dynamic_axes={"input": {0: "n"}, "output": {0: "n"}}, opset_version=17, dynamo=False)
        shrink(full, targets[part])
        full.unlink()
    return list(targets.values())


def make_vocabulary(folder: pathlib.Path, target: pathlib.Path):
    """Lists the ordinary pieces of the tokenizer in the order of their ids. The special ones before and after are left out."""
    from sentencepiece import sentencepiece_model_pb2
    source = folder / "gemma_tokenizer.model"
    if not source.exists():
        urllib.request.urlretrieve(TOKENIZER, source)
    pieces = sentencepiece_model_pb2.ModelProto.FromString(source.read_bytes()).pieces
    ids = [i for i, p in enumerate(pieces) if p.type == p.NORMAL]
    assert ids == list(range(473, 473 + len(ids))) and not any("\n" in pieces[i].piece for i in ids)
    target.write_bytes(gzip.compress("\n".join(pieces[i].piece for i in ids).encode(), 9, mtime=0))
