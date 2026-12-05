# Installing nv-vfg-vk <version>

You need an NVIDIA RTX graphics card.

## Install

```sh
tar xf nv-vfg-vk-<version>-linux-x64.tar.gz
cd nv-vfg-vk-<version>-linux-x64
./nvvfg install
```

The release includes NVIDIA's Video Frame Generation libraries, which are under NVIDIA's licence
terms, in `sdk/VideoFX/features/nvvfxvideoframegeneration/license`. The install asks you to accept
them first.

To update, do the same with the new version: your settings are kept.

## Use

Add this to a game's launch options in Steam:

- Linux game, or Windows game with Proton: `NV_VFG_VK=1 %command%`

In the game, `Shift+F8` opens the menu, and `Shift+F5` switches frame generation off and on.

## If something is wrong

```sh
~/.local/share/nv-vfg-vk/nvvfg doctor
```

It says what is missing and how to fix it.

## Uninstall

```sh
~/.local/share/nv-vfg-vk/nvvfg uninstall
```
