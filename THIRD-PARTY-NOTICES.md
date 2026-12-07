# Third-Party Notices

This project incorporates or adapts concepts, algorithms, and conventions from the following open-source projects and published techniques:

---

## SetInjectionFlag

- **Repository**: https://github.com/TaleSpire-Modding/SetInjectionFlag
- **Scope in this project**: `src/TaleSpire/InjectionFlagHelper.cs` and `LoginModListFormatter` in `src/Core/FoVLogic.cs` implement a standalone version of setting `AppStateManager.UsingCodeInjection = true` and registering the active mod entry under `"Installed Mods:"` on TaleSpire's Login screen (`"Copyright Text"`).
- **License**: MIT License

```text
MIT License

Copyright (c) 2020 Barry Coding, 2023 HolloFox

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

---

## Percentage-Closer Soft Shadows (PCSS)

- **Author / Reference**: Randima Fernando (NVIDIA Corporation), *"Percentage-Closer Soft Shadows"*, SIGGRAPH 2005 Sketches.
- **Scope in this project**: `unity_shader_builder/Assets/Shaders/FoVPcss.cginc` implements a custom dual-scale contact-hardening soft shadow filter inspired by the published PCSS algorithm.
