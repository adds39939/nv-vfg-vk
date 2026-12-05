<p align="center">
  <img src="assets/icon.svg" alt="" width="128" height="128">
</p>

<h1 align="center">nv-vfg-vk</h1>

<p align="center">Frame generation for Linux</p>

nv-vfg-vk is a Vulkan layer that uses NVIDIA's AI frame generation to multiply the frame rate of Linux and Proton games by 2x to 4x. It also works on capture cards and video files.

<p align="center">
  <img src="assets/screenshots/dark-souls-remastered.avif" alt="Dark Souls: Remastered with the nv-vfg-vk menu open, generating 4x: the game at 59 fps, the output at 240 fps" width="100%">
  <br>
  <sub>Dark Souls: Remastered with the menu open: the game's 60 fps made 240 fps at 4x, each frame made in
  1.4 ms.</sub>
</p>

## Requirements

- An NVIDIA RTX graphics card, with driver 570.190, 580.82 or 590.44 or newer in its series
- NVIDIA's Video Frame Generation libraries, which a release includes
- 64-bit games that use Vulkan, or Direct3D through Proton
- For the player: a Wayland desktop (KDE Plasma 6 has been tried); for video files, FFmpeg 9; for
  a capture card, a V4L2 one (an Elgato 4K X has been tried), and PipeWire for its sound

## Install

Download the latest [release](https://github.com/adds39939/nv-vfg-vk/releases), then:

```sh
tar xf nv-vfg-vk-<version>-linux-x64.tar.gz
cd nv-vfg-vk-<version>-linux-x64
./nvvfg install
```

This installs for your user only. The release includes NVIDIA's Video Frame Generation libraries,
under NVIDIA's licence terms: the install asks you to accept them first (`--accept-nvidia-license`
accepts them in a script). To update, do the same with the new release: your settings are kept.

`nvvfg` is then at `~/.local/share/nv-vfg-vk/nvvfg`. To run it by name, link it into your `PATH`:

```sh
mkdir -p ~/.local/bin && ln -sf ~/.local/share/nv-vfg-vk/nvvfg ~/.local/bin/nvvfg
```

## Use

Add this to a game's launch options in Steam:

| Game | Launch options |
| --- | --- |
| Linux, or Windows with Proton | `NV_VFG_VK=1 %command%` |
| Any, for one launch at 3x | `NV_VFG_VK=1 NV_VFG_VK_MULTIPLIER=3 %command%` |

In the game:

- `Shift+F8` opens the menu: frame generation on or off, the multiplier, VFG's quality, and what it
  is doing.
- `Shift+F5` switches frame generation off and on, to compare.

Both keys can be changed on the menu's Menu page.

## Settings

Settings saved from the menu go to `~/.config/nv-vfg-vk/settings.json`, for every game or for one.
They can also be changed from a terminal:

```sh
nvvfg settings keys                    # every setting, and the values it takes
nvvfg settings set vfg.multiplier 3    # saved, for every game
nvvfg ctl set vfg.quality high         # in the game that is running now
```

`NV_VFG_VK_ENABLED`, `NV_VFG_VK_MULTIPLIER`, `NV_VFG_VK_QUALITY` and
`NV_VFG_VK_SHOT_CHANGE_DETECTION` set them for one launch, in launch options.

## With nv-hdr-vk

[nv-hdr-vk](https://github.com/adds39939/nv-hdr-vk) turns a game's SDR picture into HDR. With both,
frames are generated first and each of them is then converted to HDR. These launch options keep
that order:

```sh
NV_VFG_VK=1 VK_INSTANCE_LAYERS=VK_LAYER_NVHDRVK_sdr_to_hdr:$VK_INSTANCE_LAYERS %command%
```

With `NV_VFG_VK=1 NV_HDR_VK=1` instead, which of the two comes first is chance. With nv-hdr-vk
first, frames are generated from its HDR picture, with its menu in them. `$VK_INSTANCE_LAYERS`
keeps any layers you name there for every game. A Windows game also needs what nv-hdr-vk needs for
HDR, such as `PROTON_ENABLE_WAYLAND=1`.

<p align="center">
  <a href="https://github.com/adds39939/nv-hdr-vk"><img src="assets/check-out-nv-hdr-vk.svg" alt="Check out nv-hdr-vk: RTX HDR for Linux" width="311" height="104"></a>
</p>

## Capture cards and video files

```sh
nvvfg capture --list                  # the capture cards, and what each offers
nvvfg capture --mode 4k30-hdr         # a console in 4K HDR at 30 fps, shown at 60 fps, fullscreen
nvvfg play film.mkv                   # a video file, at twice its frame rate
nvvfg play film.mkv --multiplier 4    # four times, where the display goes that high
```

In the window, `Q` switches VFG's quality between Medium and High, `H` switches a capture between
HDR and SDR by hand, and `Escape` closes it. Their settings are `nvvfg player-settings`'s, in
`~/.config/nv-vfg-vk/player.json`; options on the command line win over them.

## Troubleshooting

`nvvfg doctor` checks the GPU, the driver, the SDK (by generating a frame), the layer and the
settings, and says what to fix. The layer's log is `~/.local/state/nv-vfg-vk/layer.log`.

## Limitations

- Frames are made from 8-bit RGBA or BGRA in SDR, 10-bit A2B10G10R10 in SDR or HDR10, and 16-bit
  float (scRGB, as from a Windows game's own HDR). VFG is given 16-bit float as HDR10, so what the
  game shows beyond 10,000 nits or BT.2020's colours is held to them in the frames made. Other
  pictures are shown as the game made them, and the menu says why.
- The game's frame is shown after the frames made before it, so it reaches the display about one
  of its frames later.
- A game faster than the display divided by the multiplier is held to that rate where the driver
  has `VK_EXT_present_timing` (NVIDIA 620 has it). Without it, the made frames the display has no
  time for are dropped.
- 32-bit and OpenGL games are not generated. AMD and Intel graphics cards have no VFG.
- The menu keeps its keys and clicks from the game only on desktops with the layer-shell protocol
  (KDE Plasma, Sway, Hyprland).

## Building

This needs the .NET 10 SDK, plus clang and zlib to publish.

```sh
dotnet build NvVfgVk.slnx
dotnet test NvVfgVk.slnx
dotnet publish src/NvVfgVk.Layer -c Release -r linux-x64
dotnet publish src/NvVfgVk.Cli -c Release -r linux-x64
```

To install what you built, with the VFX SDK from NVIDIA's developer site:
`artifacts/publish/NvVfgVk.Cli/release_linux-x64/nvvfg install --sdk /path/to/VideoFX`.

The tests that need an NVIDIA graphics card, a display, the SDK in `lib/`, FFmpeg or a capture card
skip without them. The layer's tests run what was published, and say what to publish when it is
older than its source.

## More

- [docs/capture-and-play.md](docs/capture-and-play.md): every command and option of the player, and how they work

## Licence

GPL-3.0-or-later ([LICENSE](LICENSE)), with an exception that allows combining it with NVIDIA's SDK
and driver ([LICENSE-EXCEPTION](LICENSE-EXCEPTION)). NVIDIA's VFX SDK, and the libraries of it a
release includes, are NVIDIA's software, under NVIDIA's licence terms. They are not part of this
project and its licence does not cover them. [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)
lists the other works in a release.

nv-vfg-vk is not affiliated with or endorsed by NVIDIA. NVIDIA and RTX are trademarks of NVIDIA
Corporation.
