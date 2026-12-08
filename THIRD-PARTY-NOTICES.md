# Third-party notices

iPro serves its own copies of the library files below from each app's `wwwroot/lib` folder (the portal app
`IPRO.Web` and SuperAdmin `IPRO.Admin` are two sites, each with its own copy). The files are the publishers' own,
unchanged: the licence and attribution comment at the top of each file is kept, and a test
(`tests/IPRO.IntegrationTests/Batch27LibraryTests.cs`) compares the SHA-384 of every file with the value written in
`src/IPRO.Utility/LocalLibraries.cs`. No page loads these files from another site.

The version is part of the folder name. To change a version, add the new files in a new folder in both apps, change
the paths and hashes in `LocalLibraries.cs`, and update this file.

| Library | Version | Licence | Project | Where the files sit |
|---|---|---|---|---|
| Bootstrap 5.3.0 (stylesheet and script bundle) | 5.3.0 | MIT | https://getbootstrap.com | `src/IPRO.Web/wwwroot/lib/bootstrap-5.3.0/` and `src/IPRO.Admin/wwwroot/lib/bootstrap-5.3.0/` |
| Popper (inside Bootstrap's script bundle, `bootstrap.bundle.min.js`) | 2.x, the one Bootstrap 5.3.0 bundles | MIT | https://popper.js.org | the same two folders, inside the bundle |
| Font Awesome Free 6.6.0 (stylesheet and font files) | 6.6.0 | Icons: CC BY 4.0. Fonts: SIL OFL 1.1. Code: MIT | https://fontawesome.com | `src/IPRO.Web/wwwroot/lib/font-awesome-6.6.0/` and `src/IPRO.Admin/wwwroot/lib/font-awesome-6.6.0/` (`css/` and `webfonts/`) |
| Chart.js 4.4.0 (SuperAdmin only) | 4.4.0 | MIT | https://www.chartjs.org | `src/IPRO.Admin/wwwroot/lib/chart.js-4.4.0/` |

## Bootstrap 5.3.0

Copyright 2011-2023 The Bootstrap Authors. Licensed under the MIT License
(https://github.com/twbs/bootstrap/blob/main/LICENSE).

## Popper

Copyright 2019 Federico Zivolo. Licensed under the MIT License
(https://github.com/floating-ui/floating-ui/blob/v2.x/LICENSE.md). Bootstrap's script bundle includes it.

## Font Awesome Free 6.6.0

Copyright 2024 Fonticons, Inc. Font Awesome Free only; no Font Awesome Pro file is used.
Licence: https://fontawesome.com/license/free

- Icons: CC BY 4.0 (https://creativecommons.org/licenses/by/4.0/)
- Fonts: SIL OFL 1.1 (https://scripts.sil.org/OFL)
- Code: MIT License (https://opensource.org/licenses/MIT)

The attribution the CC BY 4.0 licence asks for is the comment Font Awesome places at the top of its stylesheet and
inside its font files; iPro serves those files unchanged.

## Chart.js 4.4.0

Copyright 2023 Chart.js Contributors. Released under the MIT License
(https://github.com/chartjs/Chart.js/blob/master/LICENSE.md).

## The MIT License

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to
permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
