# Third-party notices

## SharpCompress 0.50.12

NKExplorer uses SharpCompress 0.50.12 to open ZIP, 7z and RAR headers and enumerate entry metadata for fast structural inspection. SharpCompress is not used to extract archive contents.

- Project: https://github.com/adamhathcock/sharpcompress/tree/0.50.12
- Package: https://www.nuget.org/packages/SharpCompress/0.50.12
- Copyright (c) 2014 Adam Hathcock (package metadata: Copyright (c) 2025 Adam Hathcock)
- License: MIT

The MIT License (MIT)

Copyright (c) 2014  Adam Hathcock

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
THE SOFTWARE.

## SharpCompress test archive fixtures

Some smoke-test archives under `tests/NKExplorer.SmokeTests/Fixtures/Archives` are unmodified (occasionally renamed) copies of test archives from the SharpCompress 0.50.12 repository, distributed under the MIT License above. They are copied only to the smoke-test output and are not included in the NKExplorer executable, standalone publish or installer.

- Source: https://github.com/adamhathcock/sharpcompress/tree/0.50.12/tests/TestArchives/Archives
- Per-file mapping and original names: `tests/NKExplorer.SmokeTests/Fixtures/Archives/README.md`

## System.IO.Hashing 10.0.0

NKExplorer uses System.IO.Hashing 10.0.0 for the XXH3-128 hash used by NKHash. NKHash hashes only sampled file ranges; the package itself is not modified.

- Project: https://github.com/dotnet/runtime/tree/v10.0.0/src/libraries/System.IO.Hashing
- Package: https://www.nuget.org/packages/System.IO.Hashing/10.0.0
- Copyright (c) .NET Foundation and Contributors
- License: MIT (the MIT License text above also applies to this component)
