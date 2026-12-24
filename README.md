# VamPerf

VamPerf is a free add-on for **Virt-A-Mate 1 (version 1.22)**. It makes VaM run faster and load quicker, and it can make
people look more natural. It does not change VaM's own files, and you can remove it at any time.

This is the first public version, **1.0 beta**. You need your own copy of VaM. VamPerf is not made by or connected to MeshedVR.

## How much faster?

It helps most in heavy scenes. In light scenes the difference is small.

**VR** – the most fps the graphics card can reach:

| Scene | VaM alone | Performance | Balanced | Quality | Ultra |
|---|---|---|---|---|---|
| 2 people, 5 lights | 101 | **115** | 110 | 103 | 101 |
| 2 people, 13 lights | 52 | **98** | 70 | 69 | 69 |

**Desktop:**

| What | Before | After |
|---|---|---|
| 6 people, two women out of view | 100 fps | **110 fps** |
| 2560 x 1440, 13 lights, DLSS Quality | 84 fps | **95 fps** |
| 2560 x 1440, 13 lights, DLSS Performance | 84 fps | **117 fps** |
| First load of a scene with 2 people | 20.8 s | **18.4 s** |

Measured on one fast PC with an RTX 5080; every number is the middle of several runs. The VR numbers come from a simulated
headset with Quest 3 resolution and are worked out from the graphics card's time per picture. Your real fps can be lower
when the processor is the limit. Differences under 5 % are too small to be sure about. The presets changed a little after the VR
measurement.

## What it does

- **Speed:** skips lights that cannot reach a person, saves on shadows, mirrors and far-away hair, pauses soft-body physics
  for people nobody can see, and offers DLSS on the desktop (needs an RTX card).
- **Loading:** faster scene loads, a list of missing packages, and an autosave every 5 minutes (the last 5 are kept).
- **Looks:** softer, more lifelike skin with ready-made looks and sliders (F9 switches between VaM's skin and VamPerf's),
  natural eye movement, blinking and breathing.
- **Extras you switch on yourself:** a loading screen with a picture of your scene, one question for all plugins of a scene
  instead of one after the other, a plugin manager, extra shading in corners, light from HDR pictures.

Everything is off until you choose a preset or switch it on.

## Which preset should I choose?

| Preset | Choose it when | Skin |
|---|---|---|
| **Performance** | your scenes stutter, or you want the most fps in VR | VaM's own look |
| **Balanced** | you are not sure. Start here: faster, and it looks almost like plain VaM | VaM's own look |
| **Quality** | VaM already runs well and you want nicer skin | Natural |
| **Ultra** | you want the best picture, for example for screenshots | Cinematic |

`Off` switches everything off again.

## Install

1. Download `VamPerf-1.0-beta.zip` from the [Releases page](https://github.com/VamPerf/VamPerf/releases) and unpack it.
2. Close VaM. Double-click `INSTALL.cmd` and choose your `VaM.exe`.
3. Choose a preset. That is all: start VaM as always.

VamPerf needs BepInEx 5, a free mod loader. If you do not have it, the installer asks and then downloads it from its
[official page](https://github.com/BepInEx/BepInEx/releases). The files are not signed, so Windows may show "Windows protected your
PC": click "More info", then "Run anyway". Best try VamPerf on a copy of your VaM folder first.

- **Other preset:** close VaM and double-click `CHANGE PRESET.cmd`.
- **Update:** unpack the new version and run its `INSTALL.cmd`. Press Enter at the preset question to keep your settings.
- **Remove:** close VaM and double-click `UNINSTALL.cmd`. Your settings are moved to `VamPerf_backup` in the VaM folder.

Single settings are in `BepInEx\config\dev.vamperf.*.cfg` and are explained in [docs/options.md](docs/options.md). The free
[BepInEx Configuration Manager](https://github.com/BepInEx/BepInEx.ConfigurationManager) adds a settings window inside VaM (desktop
only); the plugin manager needs it. Its key F1 is also used by VaM, so pick another one in its settings.

## Known problems

- **DLSS with very fast movement** (quick arms, swinging hair) is not fully checked yet. All four presets switch DLSS on
  (desktop, RTX cards). To turn it off, set `Mode = Off` in `dev.vamperf.dlss.cfg`.
- **DLSS does not work in VR yet.** It switches itself off there.
- **VaM can crash while it loads a scene.** This is very rare: 6 times in about 1,350 starts during our tests. We do not know the
  cause yet. If it happens to you, please open an issue and name the scene.
- **VR is less tested than the desktop.** The loading screen inside the headset is untested and off.
- **Tested on one PC only:** Windows 11, RTX 5080, VaM 1.22.0.13. AMD, Intel and older cards are not tested yet, so reports are
  welcome.

## Build it yourself

You only need this if you want to change the code.

1. Install the [.NET SDK 8](https://dotnet.microsoft.com/download/dotnet/8.0), and BepInEx 5 (x64) in your VaM folder. Start VaM once and close it.
2. Only for the skin and the screen effects: install Unity 2018.1.9f2 with Unity Hub.
   Only for DLSS: unpack the [DLSS SDK](https://github.com/NVIDIA/DLSS) into this project's folder as `dlss_sdk` and install the
   Visual Studio 2022 Build Tools with C++. Without Unity or the SDK, the installer leaves those parts out.
3. Open PowerShell in this project's folder. The commands use `C:\VaM`; put your own folder there.

```powershell
powershell -ExecutionPolicy Bypass -File tools\install.ps1 -Mode Install -VamPath "C:\VaM"
powershell -ExecutionPolicy Bypass -File tools\preset.ps1 -Mode Apply -Name Balanced -VamPath "C:\VaM"
```

## Credits and licences

VamPerf's own code is free to use under the [MIT licence](LICENSE). Some parts come from others and keep their own licence:
the Bebas Neue font, the Poly Haven light pictures and a few published formulas. Everyone is named in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Thank you to the authors of BepInEx and Harmony, which VamPerf runs on.

NVIDIA DLSS technology. VamPerf uses the NVIDIA DLSS SDK under the NVIDIA RTX SDKs licence. NVIDIA, NVIDIA RTX, GeForce RTX and
DLSS are trademarks and/or registered trademarks of NVIDIA Corporation in the U.S. and other countries. VamPerf is not
sponsored or endorsed by NVIDIA.
