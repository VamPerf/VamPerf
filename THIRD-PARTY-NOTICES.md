# Third-party notices

VamPerf's own code is under the MIT licence (see `LICENSE`). The parts below come from others, or follow their published work,
and keep their own licence.

## In this repository

**Bebas Neue** (`assets/fonts`), the font of the loading screen, by Dharma Type (Ryoichi Tsunekawa). SIL Open Font License 1.1, full
text in `assets/fonts/OFL.txt`.

**Light pictures** (`assets/hdri`) from [Poly Haven](https://polyhaven.com), CC0 (public domain): "Studio Small 08" and "Pine Attic"
by Sergej Majboroda, "Lilienstein" by Andreas Mischok, "Overcast Soil (Pure Sky)" by Jarod Guest and Sergej Majboroda,
"Moonless Golf" by Greg Zaal. Details in `assets/hdri/CREDITS.txt`.

**ACES tone curve** (`VamPerfRealismGrade.shader`): Stephen Hill's fit, from the Baking Lab project. MIT, Copyright (c) 2016 MJP.
Licence text below.

**Sharpening and dithering** (`VamPerfRealismGrade.shader`), written for VamPerf after these sources:
- AMD FidelityFX Contrast Adaptive Sharpening. MIT, Copyright (c) 2017-2019 Advanced Micro Devices, Inc. Licence text below.
- [ReShade VRToolkit](https://github.com/retroluxfilm/reshade-vrtoolkit) by retroluxfilm. BSD 3-Clause, Copyright (c) 2021
  Alexandre Miguel Maia. Licence text below.
- The idea of sharpening only around the lens centre: VR_CAS by Holger Frydrych.
- The dither from Valve's talk "Advanced VR Rendering" (Alex Vlachos, GDC 2015).

## In the ready-made download, not in this repository

**DLSS** (`files/nvngx_dlss.dll`, unchanged; `VamPerfDlss.dll` is VamPerf's own link to it): NVIDIA DLSS technology. VamPerf uses the NVIDIA DLSS SDK under the NVIDIA RTX SDKs licence. NVIDIA, NVIDIA RTX,
GeForce RTX and DLSS are trademarks and/or registered trademarks of NVIDIA Corporation in the U.S. and other countries. VamPerf is
not sponsored or endorsed by NVIDIA. This software contains source code provided by NVIDIA Corporation. These files are not under the
MIT licence: `nvngx_dlss.dll` may only be used as a part of VamPerf, under NVIDIA's licence terms (`licenses/DLSS-LICENSE.txt` in the
download). It may not be changed, taken apart, or passed on by itself.

## Needed to build or run, not in this repository

**BepInEx 5** (LGPL-2.1) with **HarmonyX** (MIT) loads VamPerf into VaM. **Microsoft.NETFramework.ReferenceAssemblies** (MIT) is used
while building. **BepInEx Configuration Manager** (LGPL-3.0) is an optional settings window.

**Virt-A-Mate** by MeshedVR: VamPerf uses the program files of your own copy while building and running. None of them are in this
repository. RealismStack can switch on Unity's Post Processing Stack v1, which is part of VaM.

## How the skin was made

To match VaM's own look, the lighting formulas of the skin shader were read from VaM's compiled skin shader and written new for
VamPerf. The extra skin effects follow published research: Penner and Borshukov, pre-integrated skin (GPU Pro 2, 2011); d'Eon and
Luebke, skin diffusion (GPU Gems 3, chapter 14); Barré-Brisebois and Bouchard, translucency (GDC 2011); Kelemen and Szirmay-Kalos,
specular visibility (Eurographics 2001). The fabric sheen follows Estevez and Kulla (SIGGRAPH 2017) with Neubelt and Pettineo's
visibility term. The corner shading follows the Alchemy and SAO papers (McGuire et al., 2011 and 2012).

## Other people's mods

No code of other mods is included.
- **Timeline** by AcidBubbles (CC BY-SA): its source was read for the name of its "Is Playing" setting.
- **MisIV's VaM Patch**, and the authors it credits (**turtlebackgoofy / Evo, Ashu27, Neverm7nd, qdaro**): we studied which parts of
  VaM it improves and wrote our own versions of some of those ideas.

## Licence texts

### MIT (ACES fit, Copyright (c) 2016 MJP; FidelityFX CAS, Copyright (c) 2017-2019 Advanced Micro Devices, Inc.)

```
Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

### BSD 3-Clause (ReShade VRToolkit)

```
BSD 3-Clause License

Copyright (c) 2021, Alexandre Miguel Maia
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its
   contributors may be used to endorse or promote products derived from
   this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

```
