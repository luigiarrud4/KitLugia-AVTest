# Hop offline NTFS shrink integration

## Origin and license

The offline NTFS resize implementation is adapted from
https://github.com/Arjun-Ingole/hop, licensed under MIT.
The reviewed upstream snapshot is commit ac63adc88ce0536edd53fb9b96043eb872ac3588 (2026-11-28).
The upstream license is preserved at
KitLugia.Core/Resources/HopShrink/LICENSE.
The source files used by the KitLugia integration are:

- tools/shrink/shrink.sh: validates the target and runs ntfsresize, then updates
  only the selected GPT partition's end with sfdisk.
- tools/shrink/init: small initramfs entry point, locates partitions by PARTUUID,
  records the attempt result on the EFI System Partition, and restarts.
- tools/shrink/build.sh and tools/shrink/test.sh: reproducible image build and
  upstream real-NTFS/loop-device tests.
- src/Firmware.cs: UEFI Boot#### / BootNext handling, adapted as
  KitLugia.Core/HopFirmware.cs.

The KitLugia manager is KitLugia.Core/HopOfflineShrinkManager.cs.

## Flow

1. PartitionsPage sends every requested partition reduction through Hop. WinBoot
   keeps its existing partition-creation flow and offers Hop as its offline
   fallback when the Windows-side operation cannot make enough room.
   The WinPE buttons in PartitionsPage and WinBoot only open WinpeToolsPage;
   the user must press Prepare there before any WinPE operation is staged.
   The old automatic Emergency WinRE/DISM deployment path was removed from
   both pages.
   WinBoot first subtracts already-unallocated contiguous tail space, so it does
   not shrink more of the user's NTFS volume than the new partition actually needs.
2. The manager requires administrator + UEFI, no existing BootNext, NTFS, GPT,
   an internal disk, fully decrypted BitLocker state, a clean volume, no pending
   Windows servicing transaction, and AC power when a battery is present.
3. The upstream shrink-1 image is embedded in KitLugia.Core as a 23.05 MiB
   resource (24,166,770 bytes; SHA-256
   0643FBC16905D26719C090F2A52AB64B9AF6EA8BF6C95CE438492CF5BF4F483A).
   Its four EFI/kernel/initramfs files expand to 26.19 MiB. The ZIP and each
   extracted file are checked against pinned SHA-256 values before anything is
   copied to the ESP. Builds without the embedded resource retain an HTTPS
   download fallback with the same ZIP hash check.
4. The selected partition is recorded by GPT GUID, starting LBA, original size,
   and intended size. The upstream EFI/hop-shrink path is used because its
   initramfs writes result.txt there. An existing folder at that path is never
   overwritten.
5. A temporary UEFI entry is created and set as BootNext. The Windows Boot
   Manager is temporarily moved to the first BootOrder position so the firmware
   returns to Windows after the one-time hop boot. The exact original BootOrder
   is restored after Windows resumes. The machine restarts once.
6. The signed Fedora shim/GRUB/kernel starts the minimal initramfs. ntfsresize
   moves NTFS data, then sfdisk adjusts the selected GPT partition. The original
   partition start, type, GUID, name and attributes are preserved by the upstream
   algorithm.
7. On return to Windows, PartitionsPage or WinBoot reads the attempt ID and result,
   confirms the actual partition size by GUID, runs an online volume scan, and
   saves a local report under ProgramData/KitLugia/HopShrink/last-result.txt,
   then removes the temporary UEFI entry and its ESP payload.

## Safety boundaries

- This is not an online shrink. NTFS is resized outside Windows, but it does
  not use WinPE or Windows RE.
- BitLocker/device encryption must be fully decrypted. The manager fails closed
  if it cannot verify that state.
- The manager does not disable hibernation, alter pagefile settings, delete VSS
  snapshots, or delete the USN journal.
- The manager never starts the resize if the embedded/downloaded ZIP or any copied file fails
  its pinned hash check.
- The upstream image checks the partition GUID, start sector, original size,
  NTFS signature, hibernation marker, pending update marker and ntfsresize
  dry-run before writing. It reports failed, partial, or ok.
- A partial result is not automatically rolled back: attempting to reverse an
  interrupted NTFS metadata relocation could make recovery worse. The UI tells
  the user to stop and run chkdsk when required.
- If the firmware returns to Windows without a result file, cancellation requires
  explicit user confirmation and exact verification that the original partition
  size and start sector are unchanged. It removes only the temporary boot setup;
  it does not claim to roll back possible NTFS metadata changes.
- No resize was run on the user's actual disk during development. The loopback
  tests do not prove the full UEFI flow on this PC.

## Upstream image pin

The integration currently pins the tested upstream shrink-1 image. Upstream's
2026-11 changelog says shrink-2 is intended for a later release; it is not
silently substituted. Update the URL and all hashes only after reviewing and
testing the new image.

## Validation still requiring a disposable VM

Run upstream tools/shrink/test.sh in a Linux environment with loop devices and
NTFS tools, then test the complete UEFI BootNext flow in a disposable UEFI VM
with a GPT disk containing EFI, MSR, NTFS and Recovery partitions. Verify all
files on NTFS by hash before/after, confirm adjacent partitions are byte-for-byte
unchanged, inspect the GPT, boot Windows, run chkdsk/Repair-Volume, and verify
that the temporary UEFI entry and EFI/hop-shrink directory are removed.

## Development validation

- KitLugia Release solution build: 0 warnings, 0 errors.
- The upstream shrink test suite completed with 0 failures in WSL2 on a loopback
  disk image. WSL's kernel lacks the ntfs3 filesystem driver, so only a temporary
  test-script copy substituted ntfs-3g for the two ntfs3 mount commands; the
  upstream shrink.sh itself was not changed. The real shrink test moved about
  630 MB of NTFS data, preserved all 3,007 files by hash, retained the EFI and
  Recovery partitions, preserved the target partition's start/type/GUID/name/
  attributes, and passed the GPT and ntfsfix checks.
- The actual PC's Windows volume/ESP/BitLocker/disk health and UEFI BootOrder
  were inspected read-only. UEFI, GPT/NVMe, NTFS, FullyDecrypted BitLocker,
  Healthy/Online disk, and Windows Boot Manager entry were confirmed.
- No BootNext write, real partition resize, or firmware reboot was performed
  on the user's actual disk. The complete firmware-to-initramfs-to-Windows
  round trip remains a disposable-VM test before production use.
- The official shrink-1 release ZIP is included in the Core assembly. The
  embedded ZIP was checked against the pinned SHA-256; its compressed size is
  24,166,770 bytes and its extracted payload is 27,464,579 bytes, both below
  the 100 MB packaging limit.
- PartitionsPage no longer exposes the old Deep Shrink cascade, Defrag + Retry,
  pagefile/hibernation/VSS/USN modifications, Emergency WinRE shrink, or
  Windows online shrink path. Its normal reduction action now prepares Hop
  directly. The separate WinPE button only navigates to the WinPE tools page
  and does not prepare or schedule anything.
- The experimental $MFT::$BITMAP mover is available separately in HopsShrinkPage
  and as an explicitly labeled high-risk action in PartitionsPage. It uses
  FSCTL_MOVE_FILE while Windows is running and may leave NTFS inaccessible
  if it fails; both interfaces require multiple confirmations, and PartitionsPage
  additionally requires typing the exact target drive. It does not intentionally
  delete VSS snapshots. However, filesystem corruption can make restore points
  and all other data on the volume inaccessible.
- This $MFT experiment is distinct from the upstream Deep Shrink cascade:
  the cascade's restore blocker handler explicitly runs vssadmin delete shadows,
  while its other handlers can disable hibernation, change paging configuration,
  remove the USN journal, and run defrag. Those legacy treatments are not exposed
  in PartitionsPage or the redesigned HopsShrinkPage because they were reported
  unsuccessful in testing. Do not conflate indirect data-loss risk from the
  experimental metadata mover with intentional VSS deletion by the old cascade.
- HopsShrinkPage was rebuilt around the physical disk/partition inventory,
  read-only diagnostics, integrated Hop preparation, read-only $MFT inspection,
  and the isolated high-risk $MFT::$BITMAP experiment. It no longer exposes
  the failed defrag, VSS deletion, pagefile, hibernation, USN, or legacy WinRE
  controls.
