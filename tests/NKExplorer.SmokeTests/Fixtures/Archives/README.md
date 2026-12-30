# Archive test fixtures

All files in this folder are test archives copied from the SharpCompress 0.50.12 repository unless noted otherwise. SharpCompress is distributed under the MIT License; the full notice is in the repository's `THIRD-PARTY-NOTICES.md`.

- Upstream revision: SharpCompress tag `0.50.12`
- Upstream directory: `tests/TestArchives/Archives`
- Upstream URL: https://github.com/adamhathcock/sharpcompress/tree/0.50.12/tests/TestArchives/Archives
- Reuse terms: MIT License (see SharpCompress `LICENSE.txt` and `THIRD-PARTY-NOTICES.md`)

These files are copied only to the smoke-test output by `NKExplorer.SmokeTests.csproj`. Normal ZIP and 7z samples, byte-split copies, truncated samples and most missing-volume cases are generated inside the tests in a temporary sandbox.

| Local path | Upstream path | Notes |
| --- | --- | --- |
| `Zip/Infozip.nocomp.multi.z01` | `Infozip.nocomp.multi.z01` | Real split ZIP, first volume |
| `Zip/Infozip.nocomp.multi.zip` | `Infozip.nocomp.multi.zip` | Real split ZIP, last volume |
| `Rar/Rar4.single.rar` | `Rar4.rar` | RAR4 single-volume sample (renamed) |
| `Rar/Rar4.multi.part01.rar` … `part07.rar` | `Rar4.multi.part01.rar` … `part07.rar` | RAR4 native multi-volume sample |
| `Rar/Rar5.single.rar` | `Rar5.rar` | RAR5 single-volume sample (renamed) |
| `Rar/Rar5.multi.part01.rar` … `part06.rar` | `Rar5.multi.part01.rar` … `part06.rar` | RAR5 native multi-volume sample |
| `Rar/Rar5.header-encrypted.rar` | `Rar5.solid.encrypted_headers.rar` | RAR5 header-encrypted sample (renamed); inspected as inconclusive |
| `SevenZip/7zip-content-encrypted.7z` | `7Zip.LZMA2.Aes.7z` | Encrypted file contents with readable header/list (renamed); structure check may report no structural error |

Tests may copy and rename these files inside a temporary sandbox to exercise legacy `.rar`/`.r00` names or byte-split `.rar.001` sets. Such tests verify file-name mapping and parsing, not different compression contents.
