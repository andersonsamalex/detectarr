The models that the plugin downloads on first use. This is not a version of the plugin.

- `siglip2-b-32-256-int8-*`: [SigLIP 2](https://github.com/google-research/big_vision) B/32 by Google, Apache 2.0 licence. Changed: converted to ONNX, weights stored in 8 bits.
- `vit-l-14-int8-*`: [CLIP](https://github.com/openai/CLIP) ViT-L/14 by OpenAI, MIT licence. Changed: weights stored in 8 bits.

Made by `model/prepare.py`. Their hashes are in `ModelStore.cs`.
