# Third-party source references

## Rufus

- Upstream: https://github.com/pbatard/rufus
- Local submodule: `ThirdParty/Rufus`
- Pinned revision: `8337c3e7e534b5d5b5045dd8ecb9a7ea60e9232c`
- Upstream license: GNU GPL-3.0-or-later (`ThirdParty/Rufus/LICENSE.txt`)

The Rufus source tree is kept as a separate upstream reference and no Rufus C/C++ source is compiled or linked into KitLugia. The specific `uefi-ntfs.img` binary below is embedded as a resource. Keep upstream copyright and license notices intact and review applicable GPL/third-party component obligations before distributing the application.

`res/uefi/uefi-ntfs.img` is embedded as a binary resource by `KitLugia.Core`. It is the upstream 1 MiB FAT12 UEFI:NTFS partition image. Its component notices and Secure Boot limitations are documented in `ThirdParty/Rufus/res/uefi/readme.txt` and https://github.com/pbatard/uefi-ntfs. The UEFI:NTFS bootloader source is GPL-2.0-or-later; the image also contains third-party NTFS/exFAT drivers. Retain the original notices and signed binaries.

- Embedded image SHA-256: `72683FA1250EEEA772D3399277B434D4E55BA8DD0DC926E52D817E701FC2EB9E`.

Initialize/update the source with:

```powershell
git submodule update --init --recursive
```
