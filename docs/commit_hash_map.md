# Commit hash map / 新旧 commit hash 对照表

The git history was rewritten on 2026-12-25. Only commit messages changed; code, authors and dates did not.
Documents in this repository still cite the old hashes. Use this table to find the current ones.

| Old | New | Subject |
| --- | --- | --- |
| `492413a` | `b127899` | chore: establish Smart Track V2 M0 baseline |
| `9624112` | `d3bb9f5` | docs(architecture): finalize Smart Track V2 MVP requirements |
| `1b1be70` | `7e08dde` | feat(backend): establish PostgreSQL infrastructure |
| `4cb86f4` | `aa5fda6` | docs(architecture): update Smart Track V2 MVP requirements v1.1 |
| `efcb116` | `412ea20` | feat(backend): implement Factory Product and Barcode Profile persistence |
| `aee4f63` | `402770f` | feat(backend): implement Batch and Product associations |
| `d411180` | `94bb7cb` | feat(backend): implement global barcode uniqueness and event receipts |
| `ca602fe` | `ccbc6eb` | feat: implement fake scanning end-to-end workflow |
| `89a6404` | `1f9c795` | feat: complete Phase 1.1F operator console workflow |
| `0e3a387` | `69dbbf4` | feat: add Phase 1.1G-M1 camera traceability |
| `68df96e` | `8f3518a` | feat: add Phase 1.1G-M2 scoped fixed fields |
| `9565293` | `e456596` | feat(smarttrack): complete phase 1.1G M3-0 and M3-1 |
| `6f5d71e` | `3649185` | feat(smarttrack): complete phase 1.1G M3-2 History UI |
| `7a3a781` | `165cb45` | feat(smarttrack): complete phase 1.1G M3-3 Excel export |
| `f9d9872` | `18915b3` | feat(smarttrack): close M3-4/M4 and add Fake DEMO packaging |
| `9dcfe1a` | `bb417e2` | docs(fakedemo): record 0.1.0 manual acceptance and freeze status |
| `3737fb5` | `3d02cf5` | feat(smarttrack): add guarded SICK TCP camera adapter |
| `8cfae00` | `1483c35` | feat(smarttrack): integrate SICK camera feed into WinForms |
| `52dce64` | `b570a0b` | feat(smarttrack): add guarded Mitsubishi PLC integration scaffold |
| `656e4bb` | `c4a914e` | feat(smarttrack): integrate PLC status and reject driver feedback into WinForms |
| `d64fdeb` | `1039964` | feat(smarttrack): prepare guarded MX Component COM integration |
| `8f2f6c6` | `f805088` | feat(smarttrack): export templates, scanner select, camera tools, go-live launcher |
| `430f907` | `b46ad60` | feat(smarttrack): product details with custom titles and product barcode |
| `80dca6d` | `90ce091` | build(smarttrack): package 0.9.5-sm, migration head 0011 |
| `86176ba` | `8d10a4d` | Add login: accounts, sessions, role checks and the client login UI |
| `0ba4761` | `fff060d` | Add operator recording, audit log and account management |
| `68585b0` | `a79fb1f` | Add offline licensing and the Owner's license tool |
| `1368194` | `b905cca` | Keep the tool-written key files in LF on every checkout |
| `18a9fd1` | `86e4c27` | Package 0.10.0-sm: account management commands, guides and Leschaco tasks |
| `5e8f964` | `e3b42d3` | Add Leschaco SAP picklist import, carton barcodes and automatic export |
| `41c3cee` | `a8bcfb5` | Add per-factory feature permissions for ADMIN and OP |
| `3be50fc` | `217dd38` | Package 0.11.0-sm with Chinese and English manuals |
| `d6c2557` | `efda1fd` | No-login edition: remove accounts, sessions, permissions and license from the backend |
| `24844ab` | `f3e4685` | No-login edition: remove login, permissions and license from the client |
| `1cbc876` | `c1872dc` | Package 0.11.0-nl: no-login edition installer texts and manuals |
| `08818ed` | `0a9de72` | Show camera preview images as soon as they are complete |
| `5a4a98e` | `2515372` | Let the camera image folder live on another drive |
| `dc81496` | `080844e` | Package version 0.11.1-nl |
| `c1bddfd` | `2fe9ff3` | Customer manual: camera images, D: image folder, live view, tablet keyboard |
| `eca9f49` | `907dea3` | Start screen, AuraPlex mark and icon, HELP user manuals; package 0.11.2-nl |
| `0b45a8a` | `8f5e712` | Faster start: client first, backend started once; package 0.11.3-nl |
| `c63ac92` | `c216f58` | Faster window: pages built when first opened; package 0.11.4-nl |
| `3270b99` | `1d34058` | History Excel: Singapore time, no Operator column, widths, frozen title row, filter; package 0.11.5-nl |
| `bc1709c` | `9aa5a96` | Pages open without holding the window: made ready while idle, choice shown at once; package 0.11.6-nl |
| `655d41c` | `72e6684` | Fixed Fields: a left click selects a field again; package 0.11.7-nl |
| `94ed83b` | `8b9605f` | Excel exports: column widths fit the content; template workbooks too; package 0.11.8-nl |
| `d4dcb7d` | `d4d8fe6` | Fixed field names checked as typed; Audit log in site time without account columns; package 0.11.9-nl |
| `f530088` | `61f7c31` | Free fixed field names (revision 0020); package 0.11.10-nl |
| `40a070d` | `8f647aa` | Machine page (step 1, read only): the FUKA MC3 labeller's HMI values in Smart Track; package 0.11.11-nl |
| `91f7910` | `832d023` | Settings > Machine link: choose and test the Machine page's source; MX Component 5 64-bit reader; package 0.11.12-nl |
| `97b1297` | `27bf942` | Machine page reads through MX Component's 32-bit control in the installed (32-bit) client; package 0.11.13-nl |
| `be0e245` | `cb2a2c4` | Machine page step 2: operate the labeller from Smart Track (HMI main screen operations); package 0.11.14-nl |
| `cb7472c` | `fa22f50` | 0.11.15-nl: machine profiles make the Machine page configurable |
| `573aea4` | `31520c8` | Machine recipe follows the product; History in site time; page scroll and 4K switch fixes; 0.11.16-nl |
| `4a79450` | `cc6b4c6` | Machine page group bar: one group at a time, alarms always beside it; 0.11.17-nl |
| `a57f12f` | `55f8a12` | Machine profile Excel template: empty Profile sheet, how-to and one example row of each kind on Help |
| `29906d2` | `713ca5a` | Machine page: the group bar keeps its buttons when the profile changes while the page is hidden; 0.11.18-nl |
| `86482e9` | `711393e` | Machine page laid out like the HMI template; 0.11.19-nl |
| `eade8f1` | `fed94f3` | FUKA profile: the HMI's Auto axis screens and Weight Adjust; 0.11.20-nl |
| `9d19658` | `d8550cb` | Machine page edit mode: change the page itself, saved as a profile; 0.11.21-nl |
| `5f2a1bf` | `e283a7b` | Machine page: alarms in a strip under the tabs, one tab on the whole width; 0.11.22-nl |
| `8e763be` | `6023759` | Machine page fills its width; boxes shown without a reading; axis limit lamps, Y7; 0.11.23-nl |
| `eea35cb` | `67d25ed` | Machine page password levels, as on the HMI; 0.11.24-nl |
| `fb391c4` | `fbd59af` | Machine page Password screen, like the HMI's; 0.11.25-nl |
| `42d5c01` | `74e5649` | Passwords managed by levels; 0.11.26-nl |
| `4955b6b` | `045383b` | Machine page: HMI jogs (held), alarm history, Y10; 0.11.27-nl |
| `a348e11` | `af6a008` | Machine page panels like the HMI's framed boxes; FUKA Auto axis as the HMI screen; 0.11.28-nl |
| `931050c` | `45a5128` | Machine page: + PANEL in edit mode; new panels follow their tab; tab kept after SAVE; 0.11.29-nl |
| `38a5112` | `f32c43b` | Machine page: button status bit (HOMING.../MOVING... as on the HMI), FUKA D166 label offset; 0.11.30-nl |
| `3e10082` | `7a80b96` | Machine page laid out like the HMI screens: panels side by side, values above buttons; FUKA tabs and panels per HMI screen; 0.11.31-nl |
| `561a089` | `ac37670` | Machine page: top bar (recipe, PPM), yellow entries always clickable with a reason, LOGIN/LOGOUT, page editing moved to Settings > Machine link, FUKA no-HMI profile |
| `d4ce0eb` | `ac40094` | Smart Track recipes for a machine without HMI: RECIPE screen (list, LOAD TO MAIN, COPY FROM MACHINE, SAVE, NEW/RENAME/DELETE with confirmations), recipe 1 FUKA, MODIFIED in the top bar, product-change load from the list |
| `5c3161f` | `72c0cf6` | 0.11.32-nl |
| `f7c3bfe` | `26ecc6c` | Machine lock (licence) without changing the PLC program; 0.11.33-nl |
| `c681f37` | `2813eec` | Machine page as the HMI: Setting 3, recipe page, typing in the boxes (0.11.34-nl) |
| `f9d6ff1` | `5c4c1b2` | Machine page keeps showing numbers without the PLC, yellow entries and blue values as the HMI (0.11.35-nl) |
| `2bdb5b3` | `41809f9` | Yellow boxes change without the PLC; every setting kept in recipes (0.11.36-nl) |
| `82eb9fe` | `abd013c` | Auraplex template, fixed SYSADMIN password, faster tabs, recipe switch confirmation (0.11.37-nl) |
| `b628ad2` | `0b9040d` | Less text on every page, Machine page chapter in the manuals (0.11.38-nl) |
| `0fdaf8e` | `151aa4f` | Faster page switching: MACHINE and Settings pages built at their real size, one layout per switch (0.11.39-nl) |
| `7052568` | `1e62d16` | Shorter manuals, Machine ID masked in the screenshot (0.11.40-nl) |
| `17628de` | `fc88076` | Machine lock tool runs as a portable .exe with the key folder beside it |
| `ea12465` | `6ce33de` | New Owner key pair for machine lock codes; init command in the tool (0.11.41-nl) |
| `a408367` | `5179d10` | Vision reader for USB cameras: reads the label digit row and answers like the SICK camera |
| `21734cd` | `0fad0e0` | Trigger mode for the USB camera and NO_READ rejected |
| `07e3b21` | `0193d7a` | Write the bottle's number to the PLC before its Reject |
| `ea4110f` | `6d3d2bd` | Timing record per bottle in trigger mode |
| `22314fd` | `00d7bdf` | Start the USB camera reader with Smart Track and ship it in the package |
| `b78a963` | `db97976` | Version 0.12.0-nl: USB camera reader, trigger mode, NO_READ rejected |
| `5a7b8b7` | `ccb6d9e` | Installer scan: allow OpenCV's loader files in the USB camera reader |
| `f46402b` | `272ea6c` | Add image archive and a larger Scan details window with the picture |
| `59bbb73` | `34526c4` | Reader: Cognex camera, QR code reading and a choice of what is read |
| `71e2dff` | `fe85d92` | Console: CLEAR button for the live results list |
| `aa018ea` | `4b19751` | Version 0.12.3-nl: image archive, Cognex camera and QR code, CLEAR live results |
| `07de640` | `e4e812a` | Console: CLEAR and the row count on one compact row above Live results |
| `33a5233` | `f2a7ed8` | ui: fix 300% DPI clipping, 44px touch minimums, and ListView row height |
| `ed4212e` | `acef489` | ui: use readable neutral dashed styling for disabled buttons |
| `5184a8e` | `615c009` | ui: compact console run bar and remove reserved empty space |
| `809d33e` | `6af680f` | ui: consolidate console alerts into summary bar with details overlay |
| `c9252a8` | `a4933c9` | ui: streamline console result and camera stage layout |
| `f352471` | `9c753f4` | ui: widen live results to 4 columns with touch details button |
| `d47eeec` | `bf07393` | ui: fix settings form pair alignment, button wrapping, and list widths |
| `ff5e9de` | `afeb2ac` | ui: fix alert bar height, details panel visibility, idle spacing, and live time column width |
| `978adfd` | `40cf4d2` | Console: RED reason right under the barcode; SIM for SIMULATED in the narrow list |
| `b32b1d0` | `2552675` | Version 0.12.4-nl: console and settings layout polish |
| `0a3a964` | `8fcae96` | Console: Reject warnings open their details (double-click, Enter, DETAILS); four columns that fit |
| `b12f3d5` | `62e3172` | Version 0.12.5-nl: Reject warnings details |
| `316d47c` | `946e715` | Profiles: edit a Product in its own window, with its change history |
| `4e71cd2` | `916a951` | Version 0.12.6-nl: Product editor and change history |
| `7a9ff46` | `d6b795d` | Camera reader: read every code in the picture, choose the barcode's code type, record the label DN |
| `f8731a2` | `9c177f8` | Version 0.12.7-nl: every code read, code type, label DN |
| `31f0892` | `8644c8f` | Console: DN CHANGED notice when the selected Product's DN changes |
| `2047aeb` | `a66c971` | Version 0.12.8-nl: DN CHANGED notice |
| `a3cfb10` | `cfdae6d` | Camera reader: code quality, decoder modes, checks and more OCR (as the SICK Nova tools) |
| `19e8506` | `130b04e` | Version 0.12.9-nl: code grade, decoder modes, checks, more OCR |
| `761e5ac` | `7917e86` | Camera reader: load the text engine at start when text is looked for, not at the first bottle |
| `4d0f717` | `3d76fe1` | Camera reader: reading tools (boxes drawn on a picture, as the SICK Nova tools) |
| `ba64ada` | `ac1fe46` | Reading tools: draw boxes on a picture of the label, each a code or a text (as SICK Nova) |
| `9cbd4b3` | `320889f` | Version 0.13.0-nl: reading tools |
| `317a50b` | `d1798a3` | Camera page: show only the reader settings that the chosen camera and Read use |
| `b410cc1` | `ef8d02e` | Version 0.13.1-nl: camera reader settings shown by Read choice |
| `db2a140` | `d2f473a` | Reader never stops for one picture; a result always fits; settings and editor fixes |
| `4b8e93d` | `845b2ca` | Version 0.13.2-nl: reader never stops for one picture, results always fit |
| `c60fd5b` | `c0c5e37` | Prioritize severe and reject alerts in console summary and details |
| `24e8644` | `1db9c64` | Arrange production controls in order and show the next step from existing blockers |
| `ea90bfa` | `bcf2089` | Lead latest scan with written result and reason, separate simulation and open scan details |
| `71d532b` | `703eaf5` | Explain reject requests and distinguish warning totals, paging and stale data |
| `23b713f` | `0d01899` | Guide reading-area editing, show trial mismatches and enlarge touch targets |
| `78071c6` | `221e042` | Unify English labels and touch sizing, wrap camera hints and page wide tables across DPI scales |
| `c638e86` | `4ac3258` | Keep live result rows two lines high; RUNNING and STARTING in capitals like IDLE |
| `4f0b2e9` | `9b25b69` | Merge ui/simplify-1: first batch of simpler screens |
| `6e7c519` | `9f3c804` | Version 0.13.3-nl: simpler screens, first batch |
| `40bb51a` | `22a30cf` | Run bar keeps its height while a Product's limits are read, so the console does not jump |
| `30a786e` | `fb0d555` | Version 0.13.4-nl: console no longer jumps when the Product changes |
