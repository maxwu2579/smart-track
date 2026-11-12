# Smart Track V2 Guide: Login, Accounts and Licensing (Owner Edition) — 2026-11-04

English translation of `USER_GUIDE_LOGIN_LICENSE_20261104.md`. If the two differ, the Chinese version applies.

This guide is for the Owner (our company). It covers the private key and the SUPER account and is **not shipped to factories** with the installer. Factories get `使用说明.txt` and `README_ZH.md` in the installation folder, and the customer manual `CUSTOMER_MANUAL_20261105.html`.

The software interface is in English; buttons and page names below are written exactly as they appear on screen.

> Updated 2026-11-12: permissions are now per-feature switches (sections 2 and 4A). On a new installation every switch is off and must be turned on during installation (section 6.2, step 3). The screenshots come from a test environment, so they show a yellow *SIMULATION · CAM + PLC* tag at the top and *TEST BENCH* at the bottom right; a production installation shows neither.

---

## 1. Files

| Purpose | Location | Computer |
|---|---|---|
| Main program (after installation) | Desktop "Smart Track V2" | Factory PC |
| Generate license keys | `C:\Dev\SmartTrackV2\tools\生成授权码.cmd` (double-click) | Owner PC |
| Private key and issue log | `%USERPROFILE%\SmartTrackLicense\` (`license_private_key.pem`, `issued.csv`) | Owner PC, **never in GitHub or the installer** |
| Set the built-in SUPER password | `C:\Dev\SmartTrackV2\tools\make_super_hash.py` | Owner PC, run once before packaging |
| Local test build | `C:\Dev\SmartTrackV2-RealPlcTest\启动相机测试-完整版2.cmd` | Development PC only |

---

## 2. Roles and feature switches

There are still three roles, but what a Factory admin and an Operator can use is decided by **each factory's feature switches** (section 4A):

- **SUPER** (our company only): can use everything; the switches do not apply to SUPER.
- **Factory admin**: can use the features SUPER turned on for this factory's ADMIN.
- **Operator**: can use the features ADMIN turned on for OP, out of the features ADMIN has.

**Fixed rules that the switches cannot change:**

| Action | SUPER | Factory admin | Operator | Not logged in |
|---|---|---|---|---|
| View Console, press STOP | ✓ | ✓ | ✓ | ✓ |
| Production: select product/batch, lock and unlock the batch, START | ✓ | ✓ | ✓ | — |
| View History | ✓ | ✓ | ✓ | — |
| Settings › PERMISSIONS (set the switches) | ✓ both columns | ✓ OP column only | — | — |
| Settings › PRODUCTION DATA (clear production data) | ✓ | — | — | — |
| Create or change Factory admin accounts | ✓ | — | — | — |
| Switch factory in the top bar | ✓ | ✓ | — | — |
| TEST BENCH (test entry only) | ✓ | needs the Diagnostics switch | — | — |

**Features controlled by switches (12):**

| Feature | Where in the interface | Can be given to ADMIN | Can be given to OP |
|---|---|---|---|
| Export History | **Export…** on the HISTORY page | ✓ | ✓ |
| Products and profiles | PROFILES page | ✓ | ✓ |
| Batches | BATCHES page | ✓ | ✓ |
| SAP mappings | Settings › SAP MAPPINGS | ✓ | ✓ |
| Export templates | Settings › EXPORT TEMPLATES | ✓ | ✓ |
| Fixed fields | Settings › FIXED FIELDS | ✓ | ✓ |
| Diagnostics | Settings › DIAGNOSTICS | ✓ | ✓ |
| Camera settings | Settings › CAMERA | ✓ | **never** |
| PLC settings | Settings › PLC | ✓ | **never** |
| Accounts | Settings › ACCOUNTS (manage Operator accounts) | ✓ | **never** |
| Audit log | Settings › AUDIT LOG | ✓ | **never** |
| License | Settings › LICENSE | ✓ | **never** |

- When a feature is off, its menu and tab are not shown. The backend checks the same switches, so it is not only hidden in the interface.
- Camera and PLC settings are stored in local files on the factory PC. The backend cannot control them, so they are only blocked in the interface; someone who knows computers can still edit the files directly.
- **SUPER is built into the software**, username `super`; the Owner sets the password before packaging (section 7). Factories have no SUPER; the highest they get is Factory admin.
- A new installation has only the SUPER account. We create the first Factory admin with SUPER.
- STOP can always be pressed, regardless of login, switches or license.

The picture below shows what an Operator sees with only *Export History* and *Diagnostics*: the top bar has only CONSOLE, HISTORY and SETTINGS; Settings has only DIAGNOSTICS; there is no TEST BENCH.

![Interface after an Operator logs in](images/manual_20261112/op-settings.png)

---

## 3. Logging in

![Login window](images/manual_20261112/login.png)

- Click the user button at the top right → enter *Username* and *Password* → **Log in**.
- After logging in, click the same button to choose:
  - **Switch user…**: another person logs in; **production does not stop**.
  - **Change password…**: change your own password.
  - **Log out**: log out. Running production does not stop either.
- Passwords are 8–128 characters. Usernames start with a letter and may contain letters, digits and `_ . -`, up to 64 characters, case-insensitive.
- **Five wrong passwords in a row lock the account for 5 minutes.** Wait 5 minutes, or run the management command `account-unlock` on the factory PC to unlock immediately (section 8).
- After 24 hours without any activity the user is logged out automatically, with the message *Your session has ended. Log in again.*

---

## 4. Account management (Settings › ACCOUNTS)

A Factory admin needs the *Accounts* switch to open this page and can only manage Operators. SUPER can always open it.

![ACCOUNTS page](images/manual_20261112/accounts.png)

**Create an account**
1. Log in as SUPER or Factory admin.
2. Select the Factory in the top bar first.
3. Open **Settings › ACCOUNTS** → **New account…**.
4. Fill in the following and click **Save**:
   - *Username*, *Display name*;
   - *Role*: Operator or Factory admin. Only SUPER sees the Factory admin option;
   - *Password*, *Confirm password*.

<img src="images/manual_20261112/new-account.png" alt="New account window" width="240">

- The old per-Operator *Allow History export* tick box **has been removed**. Whether Operators can export is now set for the whole factory: *Export History* in the OP column of PERMISSIONS (section 4A). On upgrade, if at least one Operator had export ticked, OP export is turned on for that factory.

**Change an account**
- Select an account in the *Accounts* list; under *Selected account* on the right you can change:
  - *Display name*;
  - *Active*: untick to disable the account; it can no longer log in from that moment.
- Click **Save changes**.
- Forgotten password: select the account → **Reset password…** and set a new one.

**Record the scan operator**
- The *Scan records* box on the same page has the option *Record the logged-in operator with each scan*.
- When ticked, every scan record stores the person logged in at the time. History gets an Operator column, and so do exported files.
- Off by default. Turn it on if the factory asks for it.

---

## 4A. Feature switches (Settings › PERMISSIONS)

One table per factory: the rows are the 12 features, the columns are ADMIN and OP. Tick, save, and the change takes effect immediately.

![PERMISSIONS page as seen by SUPER](images/manual_20261112/permissions-super.png)

**How SUPER uses it**
1. Select the Factory in the top bar first (switches are separate for each factory).
2. Open **Settings › PERMISSIONS**.
3. In the *ADMIN* column, tick the features this factory's Factory admin may use → **Save ADMIN**.
4. If needed, tick the features Operators may use in the *OP* column → **Save OP**. When the factory has no Factory admin yet (for example during installation), SUPER can set the OP column directly.
5. Only one column is saved at a time. If you changed both, click both save buttons.

**What a Factory admin sees**: the ADMIN column is grey and read-only; there is only a **Save OP** button; the OP column can only tick features the ADMIN column already has.

![PERMISSIONS page as seen by a Factory admin](images/manual_20261112/permissions-admin.png)

**Rules**
- The OP column can only tick features that are on in the ADMIN column. The last column, *Operator availability*, says *Available* (can be given to OP), *Enable ADMIN first* (ADMIN does not have it yet), or *Never available to operators* (never for OP; the box is dark).
- **When SUPER turns off a feature for ADMIN, the same feature is also turned off for OP.** If SUPER later turns it back on for ADMIN, OP does not get it back automatically; ADMIN has to tick it again.
- People already logged in get the new permissions the next time they click a menu or switch pages; no need to log in again. If someone is on a page that was just turned off, the backend refuses their next action; after switching pages that page is no longer shown.
- If two people change the same factory's switches at the same time, the one who saves second is told the data is out of date; click **Reload** and make the change again.
- Every save is written to the audit log (section 5): which role had which features turned on or off, and any OP features turned off as a result.

**Defaults**
- **New installation: everything off.** A Factory admin who logs in has no settings at all, not even History export, until SUPER turns them on. So step 3 of section 6.2 must be done during installation.
- **Factories upgraded from an older version: everything on for ADMIN**, as before the upgrade; for OP only *Export History*, and only if someone had export ticked before.

---

## 5. Audit log (Settings › AUDIT LOG)

The following events are recorded automatically. Records can only be added; they cannot be deleted or changed in the interface:

- login, failed login, lockout after wrong passwords, logout;
- account created, account changed, password changed, password reset;
- production started, production stopped (with product, batch and session number);
- feature switches changed (*Role permissions changed*);
- SAP picklist imported, automatic export written, production data cleared;
- settings changed: only which page and which field names were changed, not the values;
- license key entered, license clock reset by management command.

![AUDIT LOG page](images/manual_20261112/audit-log.png)

---

## 6. Licensing

### 6.1 Rules

- **The license only blocks START.** Without a license, or after it expires, START cannot be pressed; if it expires during production, production **does not stop**, and STOP always works.
- When less than 3 days remain, a yellow notice appears at the top: *The license expires in … Renew it in Settings › LICENSE.*
- License keys come in 4 durations: 3 days, 1 week (7 days), 1 month (30 days), 1 year (365 days).
- **Start time**: counted from **00:00 UTC (08:00 Beijing time) on the day after** the key was generated; the day of generation does not count.
  - Example: a 3-day key generated on 11-04 expires on 11-08 at 08:00 Beijing time.
- **Renewal**: if the license has not expired, the new key's duration is added to the current expiry date; if it has expired, the new key counts from its own start time.
  - Example: currently expires on 12-07; a 30-day key makes it expire on 01-06.
- Each key **can be used only once** and must be entered **within 14 days** of being generated.
- A key is bound to one computer's Machine ID. After changing the computer or reinstalling Windows the Machine ID changes and a new key is needed.
- The expiry date is always recalculated from the signed keys, so a factory cannot extend it by editing the database.
- **Changing the computer clock**:
  - If the clock is set back by more than 24 hours, the status becomes *The computer's clock was set back* and START is blocked. Setting the correct time again restores it.
  - If the clock was once set far into the future and then corrected, this is also treated as setting it back. In that case run `license-clock-reset` on the factory PC (section 8). The command does not change the expiry date.

### 6.2 Setting up a new computer (on site)

1. Install, then double-click the desktop icon for the first time and fill in the factory and station (see `使用说明.txt`).
2. Log in as **SUPER** → **Settings › ACCOUNTS** → create a **Factory admin** for the factory, and some Operators if needed.
3. **Turn on the feature switches**: **Settings › PERMISSIONS** → tick the ADMIN column as agreed with the customer → **Save ADMIN**; if needed tick the OP column → **Save OP** (section 4A). **Without this step the customer's Factory admin cannot change anything.**
4. Open **Settings › LICENSE** → **Copy Machine ID** (format `XXXX-XXXX-XXXX-XXXX`) → send it to the Owner.
5. The Owner generates a key (6.3) and sends it back to the site.
6. Paste the key into *Enter a license key* → **Apply key**. The page shows *License updated. It now expires on …* and the *Time remaining*.
7. Log in once with the customer's Factory admin account and check that the menus match what was agreed.

For a renewal only steps 4–6 are needed.

![LICENSE page](images/manual_20261112/license.png)

### 6.3 Generating a license key (Owner PC)

1. Double-click `C:\Dev\SmartTrackV2\tools\生成授权码.cmd`.
2. Enter, in order:
   - **Private key passphrase**: not shown on screen;
   - **Machine ID**: with or without dashes, upper or lower case;
   - **Duration**: 1 = 3 days, 2 = 1 week, 3 = 1 month, 4 = 1 year;
   - **Note**: for example the factory name; may be empty.
3. The screen shows the key, the Machine ID, the duration and "must be entered before YYYY-MM-DD". Copy the key and send it to the factory.
4. Every key issued adds a line to `issued.csv` (time, Machine ID, days, key_id, note). The key itself is **not recorded**.

Other commands, run in `C:\Dev\SmartTrackV2`:

```
backend\.venv\Scripts\python.exe tools\license_tool.py verify <license key>
backend\.venv\Scripts\python.exe tools\license_tool.py change-passphrase
```

- `verify`: when a factory says a key does not work, checks the signature and shows the Machine ID, duration and generation date in the key. No passphrase needed.
- `change-passphrase`: changes the private key passphrase; the key itself stays the same. Keys already issued and computers already installed are not affected.

### 6.4 Keeping and handing over the private key

- **Private key folder**: `%USERPROFILE%\SmartTrackLicense\`.
- **Backup**: copy the whole folder to an encrypted USB drive and remember the passphrase separately.
- **If it is lost**: if the private key or passphrase is lost, no more keys can be issued for computers already installed; the only way out is a new key pair, a new package and reinstallation.
- **Consequences of regenerating**: running `init` again creates a new key pair; all keys issued before become invalid, and computers already installed will not accept the new keys.
- **Never share**: do not send the private key, the passphrase or license key text by chat, email or GitHub.
- **Handing over to the company**:
  1. Copy the `SmartTrackLicense` folder and the repository to their computer.
  2. Tell them the passphrase in person.
  3. They immediately run `change-passphrase` and set their own passphrase.
- The key tool currently depends on `C:\Dev\SmartTrackV2\backend\.venv` on the development PC. A standalone key tool package for the company **has not been made yet**.
- A test passphrase is in use now. Before real use, run `change-passphrase` to set the real one; there is no need to regenerate the key pair.

---

## 7. Built-in SUPER password (once, before packaging)

Run in `C:\Dev\SmartTrackV2`:

```
backend\.venv\Scripts\python.exe tools\make_super_hash.py
```

- Enter the password twice (not shown), at least 16 characters. The software stores only a PBKDF2 hash, not the password.
- Package again afterwards. Computers installed from then on use this SUPER password.
- Computers already installed keep their old SUPER password.
- All new installations share the same SUPER password; keep it secret. If you are worried about a leak, log in as SUPER on each factory PC → **Change password…** to change it individually.
- If the SUPER password or the license public key is not set, `build.py` refuses to package and says which tool to run.

---

## 8. Management commands (factory PC)

Open PowerShell in the installation folder (`C:\Program Files\SmartTrackV2` for the installed version). Use the Windows account that did the first-time setup:

```powershell
.\Manage-SmartTrack.cmd -Kind production account-list
.\Manage-SmartTrack.cmd -Kind production account-unlock --username admin
.\Manage-SmartTrack.cmd -Kind production account-add --factory-code F01 --role FACTORY_ADMIN
.\Manage-SmartTrack.cmd -Kind production license-status
.\Manage-SmartTrack.cmd -Kind production license-clock-reset
```

| Command | Purpose |
|---|---|
| `account-list` | Lists all accounts: username, role, factory, active |
| `account-unlock` | Removes a lockout caused by wrong passwords immediately |
| `account-add` | Creates a Factory admin or an Operator (`--role OPERATOR`). Asks for username, display name and password (password twice, not shown). Use it when a Factory admin has forgotten the password and we are not on site: create a new Factory admin first |
| `license-status` | Shows the Machine ID, license status and expiry (UTC) |
| `license-clock-reset` | After the computer clock was wrong and has been corrected, makes the software accept the current time; the expiry date does not change |

### 8A. No station credential (on-site troubleshooting)

If the client shows a yellow *No backend business connection is configured (no station credential). The operator areas are inactive.* at the top, this computer's station credential file is missing or not set up. In that case:

- the login button is not shown and nobody can log in;
- only CONSOLE and **Settings › DIAGNOSTICS** can be opened; Camera, PLC and all other settings pages cannot;
- ask the site to click **Export diagnostics…** in DIAGNOSTICS and send us the diagnostics package (steps in `现场出问题时如何发送诊断包.md`). The package contains no database, passwords or images.

![Without a station credential only DIAGNOSTICS can be opened](images/manual_20261112/no-credential.png)

### 8B. Clearing production data (SUPER only)

To remove the scan records made during commissioning before go-live: **Settings › PRODUCTION DATA**. Stop production first. The page shows how many scans, batches and SAP mappings exist now; you can choose to clear the batches and SAP mappings too; the database is backed up automatically before clearing. Products, barcode profiles, settings, accounts, the license, export templates and the audit log are kept. Details in section 11.5 of the customer manual.

![PRODUCTION DATA page](images/manual_20261112/production-data.png)

---

## 9. Pre-packaging checklist

| Item | Status |
|---|---|
| License key pair (`license_tool.py init`) | Done (test passphrase; change before real use) |
| Built-in SUPER password (`make_super_hash.py`) | **To be run by the Owner** |
| Account and license commands in the management script | Done |
| `使用说明.txt`, `安装前说明.txt`, `README_ZH.md` in the installer updated | Done |
| Version `0.10.0-sm`, migration 0014 | Done (for 0.10.0-sm) |
| Next version: migrations up to 0019 (SAP 0015–0018, feature switches 0019), version number | **Decide when packaging** |
| `cryptography==44.0.3` installed in the packaging environment | Done |
| Full test run once | Before packaging. The feature-switch round ran the full suite once with 5 failures; after fixing them only the 176 related tests were rerun |
| `使用说明.txt` in the installer says "after installation, first turn on the ADMIN switches in PERMISSIONS" | **Do when packaging** |
| Installation test on a spare PC | After packaging |

---

## 10. Local test build

- Double-click `C:\Dev\SmartTrackV2-RealPlcTest\启动相机测试-完整版2.cmd`.
- Test accounts are `super`, `admin`, `op1` (cannot export) and `op2` (can export); the password for all is `test1234`.
- **Note:** this test build predates the feature switches. Per-person export has been removed, so this launcher must be updated before it is used with the new code; otherwise it may fail to start, or `op1` and `op2` will no longer differ in export rights.
- Every start uses a fresh test database: licenses, new accounts and scan records are all cleared when it closes.
- When finished, close the software window first, then press Enter in the command window.
