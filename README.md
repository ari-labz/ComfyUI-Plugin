# ComfyUI plugin for ARI

Lets Ari generate pictures with Stable Diffusion through [ComfyUI](https://github.com/comfyanonymous/ComfyUI).

- **Managed (default):** installs ComfyUI natively in `~/comfyui` with its own Python environment, starts it on the first picture and stops it after a while unused, so it doesn't hold memory your language models need. Native rather than Docker because a container on a Mac can't use the GPU. An existing `~/comfyui` install and its models are reused.
- **Use my own ComfyUI:** draws on a ComfyUI already running elsewhere (another machine, say). The plugin never starts or stops it.

The plugin only switches on when there is an image model to draw with. Without one its status says what to do: put a `.safetensors` checkpoint in `models/checkpoints`, or paste a Hugging Face link in **Model to download** and press **Download model** (only `.safetensors` from Hugging Face are fetched).

## Tools

- `generate_image`: text-to-image, or from pictures in the conversation. Models that read references (FLUX.2, Qwen-Image-Edit) keep the character, outfit or style in up to 4 pictures and draw something new around them; other models paint over the first picture (img2img). The picture goes to Ari first, so she checks it against what she asked for before anyone sees it.
- `present_image` (built into ARI) then shows it in the app, or sends it as an attachment on Discord.
- `generate_video`: a short clip (1-5 s, no sound) with a Wan model, from text or a starting picture. Ari checks a still from the middle, then sends the MP4 with `deliver_file`.

## Models

Ari can choose the model for each picture, and knows how to use each one. Every model in `models/checkpoints`, `models/unet` and `models/diffusion_models` is found by itself: its kind (SDXL, Pony, FLUX.1, FLUX.2, Qwen-Image, Qwen-Image-Edit, Anima, Wan) is read from the file's own layer names, and its text encoder and VAE are picked from what's installed. Each kind comes with a usage card: tags or sentences, whether it reads references, and good settings. Prompts written as sentences for a tag model are sent back with an example, and a reference sent to a model that can only paint over it points Ari to one that reads references.

With **Look models up online** on, each file's SHA-256 is looked up on Civitai once, so Ari also learns the model's trigger words and the settings its creator recommends. Only the hash is sent.

Pictures are saved to the conversation's scratchpad and removed from ComfyUI's output folder, so they go when the conversation does.

LoRAs are chosen per picture, on top of the model. List them in `loras.json` in the plugin's folder, with the files in ComfyUI's `models/loras`. A LoRA only works with models of its own family (sdxl and pony share one):

```json
[
  { "name": "hero", "file": "hero.safetensors", "family": "sdxl", "trigger": "hero_char", "strength": 1.0, "about": "draws my hero character" }
]
```

`models.json` in the plugin's folder is optional: use it to name models, choose the default, add notes or override settings. List them in `models.json` in the plugin's folder: the first is the default, and each note tells Ari what the model is good at.

```json
[
  { "name": "anime", "file": "someAnimeModel.safetensors", "family": "sdxl", "about": "anime and characters; tag prompts" },
  { "name": "photo", "file": "somePhotoModel.safetensors", "family": "sdxl", "about": "photorealism; tag prompts", "steps": 30, "cfg": 5, "sampler": "dpmpp_2m karras" }
]
```

Families: `sdxl` and `pony` (one checkpoint file), and `flux`, `flux2`, `qwen`, `qwen-edit`, `anima` and `wan` (video), which also name their text encoder (`clip`, plus `clip2` for FLUX.1) and `vae`. Those load `.gguf` files through the [ComfyUI-GGUF](https://github.com/city96/ComfyUI-GGUF) add-on, installed in ComfyUI's `custom_nodes`.

A `flux2` entry can also name a `lora` (a file in `models/loras`) and a `lora_strength` (default 1). List the same model file twice to offer it with and without the LoRA.

## Settings

Image model, steps, picture size, prompt strength (CFG), sampler and scheduler, how long to keep ComfyUI loaded, and **Always avoid**: tags added to every negative prompt, which only the owner can have lifted for one picture. ComfyUI's output goes to `comfyui.log` in its folder.

Needs ARI 0.14.0 or later.

## Packing

`python3 pack.py <version>` writes `comfyui.ari`.
