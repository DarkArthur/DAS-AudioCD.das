# Changelog

## [1.6.1](https://github.com/DarkArthur/DAS-AudioCD.das/compare/v1.6.0...v1.6.1) (2026-12-14)


### Bug Fixes

* **burn:** cue sheet absolute time in binary, not BCD (v2 Req. 7.1) ([563c97c](https://github.com/DarkArthur/DAS-AudioCD.das/commit/563c97c7504794f4a036c1d9f49f28d6476a9e14))
* **disc:** a blank CD-R/RW is shown as blank, not as a READ TOC error ([19c1c6e](https://github.com/DarkArthur/DAS-AudioCD.das/commit/19c1c6e2891b86090802ee9e822170eee2c66844))

## [1.6.0](https://github.com/DarkArthur/DAS-AudioCD.das/compare/v1.5.0...v1.6.0) (2026-12-14)


### Features

* **burn:** bit-perfect verification against the Disc_Image (v2 Req. 7.5, 11.2, 12.1) ([67cd006](https://github.com/DarkArthur/DAS-AudioCD.das/commit/67cd0064e95402029ced389dfee8c0a0f1312422))
* **burn:** Burn_Job archive and overall outcome (v2 Req. 12.3, 16) ([a5fe3b5](https://github.com/DarkArthur/DAS-AudioCD.das/commit/a5fe3b5f6ef3c46d33de2e6a9aa2d1853d078877))
* **burn:** conversion in the Masterizza view (v2 Req. 21.2, 21.7-21.9, 21.12) ([f4afff4](https://github.com/DarkArthur/DAS-AudioCD.das/commit/f4afff4df60a15d8f518eca9764dd178d8725399))
* **burn:** hi-res Sorgente reading and explicit conversion to 16/44.1 (v2 Req. 21) ([b125a25](https://github.com/DarkArthur/DAS-AudioCD.das/commit/b125a25f7c794edd6a4c774751b61f1937aed256))
* **burn:** real writing, CD-RW erase and checks after the burn (v2 Req. 9.6-9.8, 10.1, 12) ([2fbc638](https://github.com/DarkArthur/DAS-AudioCD.das/commit/2fbc638efa507cc18ff4ff29ab3ece052af8c690))
* **burn:** sample rate converter and TPDF dither (v2 Req. 21, tasks 7.2-7.4) ([e64387e](https://github.com/DarkArthur/DAS-AudioCD.das/commit/e64387e593e7d618ad50590567b51494ba2e86cf))
* **burn:** track list editor in the Masterizza view (v2 Req. 20) ([d52d274](https://github.com/DarkArthur/DAS-AudioCD.das/commit/d52d274b9730b588a0c7165a8d4253abde26c29a))

## [1.5.0](https://github.com/DarkArthur/DAS-AudioCD.das/compare/v1.4.0...v1.5.0) (2026-12-11)


### Features

* **burn:** SAO write session with Test_Write (milestone B2) ([faf57d8](https://github.com/DarkArthur/DAS-AudioCD.das/commit/faf57d8ccb5ff3f7787ce1e52583bc5a56042dad))

## [1.4.0](https://github.com/DarkArthur/DAS-AudioCD.das/compare/v1.3.3...v1.4.0) (2026-12-11)


### Features

* **burn:** milestone B1, write capabilities, project and Red Book validation ([b9f911f](https://github.com/DarkArthur/DAS-AudioCD.das/commit/b9f911fd0f99978d787b8ff1ddc48fddba8da956))

## [1.3.3](https://github.com/DarkArthur/DAS-AudioCD.das/compare/v1.3.2...v1.3.3) (2026-12-11)


### Bug Fixes

* **core:** run scanner probes on a dedicated thread so a busy thread pool cannot time them out ([6ffee2d](https://github.com/DarkArthur/DAS-AudioCD.das/commit/6ffee2dcc8d8dae42de335bd92e23c35e8212f06))

## [1.3.2](https://github.com/DarkArthur/DAS-AudioCD.das/compare/v1.3.1...v1.3.2) (2026-12-11)


### Bug Fixes

* **app:** keep the selected drive after refresh, or select the first identified one ([7f530aa](https://github.com/DarkArthur/DAS-AudioCD.das/commit/7f530aae96641b99dc680bd16cb4156cc2191db2))
* CD scan and verification through USB bridges and OEM Lite-On DH16AFSH ([ea87688](https://github.com/DarkArthur/DAS-AudioCD.das/commit/ea87688dec596139380ca4e8008bae13822896d3))
* **scsi:** fall back from READ CD flags 0x12 to 0x14 when the drive refuses C2 pointers ([618448d](https://github.com/DarkArthur/DAS-AudioCD.das/commit/618448d8fe2da00d6a2a4844bfc7dceed2414bb7))
* **scsi:** split READ CD that exceeds the adapter's maximum transfer length ([57b3451](https://github.com/DarkArthur/DAS-AudioCD.das/commit/57b34516ae8b110e4fd041bd350ae4fdf4211bda))

## [1.3.1](https://github.com/DarkArthur/DAS-AudioCD.das/compare/v1.3.0...v1.3.1) (2026-11-27)


### Bug Fixes

* **ci:** wait only for CI checks before auto-merging, the job no longer waits for itself ([8dda5b6](https://github.com/DarkArthur/DAS-AudioCD.das/commit/8dda5b6962bdbd3df4d098b5a963263b2a43454a))

## [1.3.0](https://github.com/DarkArthur/DAS-AudioCD.das/compare/v1.2.0...v1.3.0) (2026-11-27)


### Features

* release under GPL-2.0-or-later, holder DarkArthur DAS, update check from the latest public release ([1ef1e66](https://github.com/DarkArthur/DAS-AudioCD.das/commit/1ef1e66837d6c1bb065b76fd95b7427d8ca94d6d))

## [1.2.0](https://github.com/DarkArthur/DAS-AudioCD.das/compare/v1.1.0...v1.2.0) (2026-11-27)


### Features

* **app:** notify when a newer version is published (version.json), configurable source, disabled by default ([fbd73f1](https://github.com/DarkArthur/DAS-AudioCD.das/commit/fbd73f118fb455f4585095984023f7219d0ad736))

## [1.1.0](https://github.com/DarkArthur/DAS-AudioCD.das/compare/v1.0.1...v1.1.0) (2026-11-27)


### Features

* **installer:** guided Windows setup (Inno Setup) attached to every release ([ebe6c1f](https://github.com/DarkArthur/DAS-AudioCD.das/commit/ebe6c1f8e29d2e57162053775b1159ec393bc216))

## [1.0.1](https://github.com/DarkArthur/DAS-AudioCD.das/compare/v1.0.0...v1.0.1) (2026-11-27)


### Bug Fixes

* **design:** card padding token is a Thickness, app failed to start with a Double cast error ([96cfba5](https://github.com/DarkArthur/DAS-AudioCD.das/commit/96cfba55ca1603ecc5286a1974287e6b1827aae5))

## 1.0.0 (2026-11-27)


### Features

* implement DiscCheck M0-M8 (scanners, pipeline, verify, history, compare, export, degradation, DAS.Design.Charts) ([61bd26b](https://github.com/DarkArthur/DAS-AudioCD.das/commit/61bd26b80df192b4569856ed61bd54ad09f111bb))


### Bug Fixes

* **ci:** cache NuGet by project files, the repo has no packages.lock.json ([abf9f15](https://github.com/DarkArthur/DAS-AudioCD.das/commit/abf9f1519da13bf85d2836754b5daaf58657074e))
* **ci:** keep DAS.Design asset bytes unchanged on Windows checkout ([9167507](https://github.com/DarkArthur/DAS-AudioCD.das/commit/9167507d211dbe951d5c7776f0b70a2742967cd6))
