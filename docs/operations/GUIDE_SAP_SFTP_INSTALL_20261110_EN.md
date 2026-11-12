# Installation Guide: SFTP Server, SAP Picklist Import and Automatic Export (Leschaco) — 2026-11-10, updated 2026-11-12

English translation of `GUIDE_SAP_SFTP_INSTALL_20261110.md`. If the two differ, the Chinese version applies.

Requirements are in `REQ_LESCHACO_SAP_DN_SFTP_20261106.md`. Section 2 checks the SFTP server step by step following the old *Sftp_setup.docx*; the other sections set up V2.

This guide contains no passwords. The Smart Track screenshots come from a test environment (folders and data are for demonstration), so they show a yellow *SIMULATION · CAM + PLC* tag at the top; a production installation does not.

## 0. Differences from the old version

The customer's EDI system (Seeburger) uploads picklist CSV files from outside to the industrial PC over SFTP and collects export files from it. **The SFTP server is the Windows built-in OpenSSH on the industrial PC**; it is not part of Smart Track. The old version and V2 both run on the same industrial PC as the SFTP server.

![How SFTP, the folders and Smart Track work together](images/manual_20261112/sftp-flow.png)

| | Old version | V2 |
|---|---|---|
| How picklists are read | Built-in SFTP client logs in with username and password to the SFTP server **on the same PC** (Host `192.168.3.10`, which is the industrial PC itself) and downloads `/test` every 60 seconds | **Reads the local folder directly**: `C:\SFTP\sftp_leschaco\incoming`, every 60 seconds. Does not log in to SFTP and does not store the SFTP password |
| Where it is set up | *Settings › SFTP Setup* in the interface; the password is shown in plain text | Management commands `sap-import` and `sap-export`. Status on the right of **SETTINGS › SAP MAPPINGS** |
| When the password stops working | Picklists can no longer be read (the old version on site shows `Permission denied (password)`) | Not affected. Only Seeburger needs this password |
| Export | Manual export from History Logs only | Can also export automatically to `outgoing`, collected by Seeburger |

Limitation: V2 can only read folders on **the same computer**. If a future customer's SFTP server is on another computer, more development is needed.

## 1. Preparation

- Access to the industrial PC with an **administrator** Windows account.
- The approved SFTP username and password. Only needed when creating the account, resetting the password or testing a login; V2 itself does not need them.
- Information about the customer's network, if the connection from outside is to be tested.
- Smart Track V2 with this feature installed and first-time setup done; database migrated to `0017` or later (the version with feature switches is `0019`); run `migrate` once after upgrading.
- Every product's **Product code is its SAP code** (6 digits, e.g. `113322`).
- **Feature switches:** for the customer's Factory admin to see **SETTINGS › SAP MAPPINGS** (mappings, import and export status), SUPER must turn on *SAP mappings* for this factory's ADMIN in **SETTINGS › PERMISSIONS**; to let operators see it too, also turn it on for OP. New factories start with every switch off.

Open PowerShell as administrator: type PowerShell in the Start menu, right-click *Run as administrator*.

## 2. Check the SFTP server (following *Sftp_setup.docx*)

The Leschaco site is already set up; this section is only for **checking**. Steps marked "after approval" must first be approved by the Owner or the customer's IT.

### 2.1 Is OpenSSH Server installed

```powershell
Get-WindowsCapability -Online | Where-Object Name -like 'OpenSSH.Server*'
```

- `State : Installed`: installed, continue.
- `State : NotPresent`: not installed. After approval, install it and check again; it must show `Installed`:

  ```powershell
  Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0
  ```

  Installation uses Windows Update. If the industrial PC has no internet access, ask the customer's IT for an offline installation method.

### 2.2 Service running and starting automatically

```powershell
Get-Service sshd
Start-Service sshd                                # when it shows Stopped
Set-Service -Name sshd -StartupType Automatic
```

If it will not start, do not keep changing settings. Run the configuration check in 2.5 first; if it reports errors, hand over to the Owner or the customer's IT.

### 2.3 Port 22 and the firewall

```powershell
Test-NetConnection localhost -Port 22             # TcpTestSucceeded must be True
Get-NetFirewallRule -Direction Inbound -Enabled True -Action Allow | Get-NetFirewallPortFilter | Where-Object LocalPort -eq 22
```

If the second command prints nothing, there is no inbound rule allowing port 22, and connections from outside cannot get in. After approval, add one:

```powershell
New-NetFirewallRule -Name OpenSSH-Server-In-TCP -DisplayName 'OpenSSH Server (sshd)' -Enabled True -Direction Inbound -Protocol TCP -Action Allow -LocalPort 22
```

*Sftp_setup.docx* does not check the firewall; this step is new.

### 2.4 SFTP account `sftp_leschaco`

```powershell
Get-LocalUser -Name sftp_leschaco | Format-List Name,Enabled,PasswordRequired,PasswordExpires
```

| Item | Requirement |
|---|---|
| `Enabled` | `True`. If `False`, after approval run `Enable-LocalUser -Name sftp_leschaco` |
| `PasswordRequired` | `True` (password login) |
| `PasswordExpires` | **Empty (never expires)**. If it has a date, Seeburger can no longer connect once it passes. After approval run `Set-LocalUser -Name sftp_leschaco -PasswordNeverExpires $true`. *Sftp_setup.docx* does not have this item; it is new |

- The account does not exist: create it only when the Owner confirms it is needed. The password is not shown on screen:

  ```powershell
  $Password = Read-Host "Enter the approved SFTP password" -AsSecureString
  New-LocalUser -Name sftp_leschaco -Password $Password -Description "SFTP user for Leschaco CSV upload" -AccountNeverExpires -PasswordNeverExpires
  ```

- Password forgotten: **do not create a second account**. After approval reset it, and then **be sure to give the new password to the customer**, or Seeburger will not be able to connect:

  ```powershell
  $Password = Read-Host "Enter the approved new SFTP password" -AsSecureString
  Set-LocalUser -Name sftp_leschaco -Password $Password
  ```

### 2.5 Restricting the SFTP folder (`sshd_config`)

```powershell
Select-String -Path C:\ProgramData\ssh\sshd_config -Pattern 'Match User|ChrootDirectory|ForceCommand'
```

The **end** of the file must contain this block; it keeps the SFTP account inside its own folder:

```
Match User sftp_leschaco
    ChrootDirectory C:\SFTP\sftp_leschaco
    ForceCommand internal-sftp
    PasswordAuthentication yes
    AllowTcpForwarding no
    X11Forwarding no
```

Change it only after approval (`notepad C:\ProgramData\ssh\sshd_config`). After changing, check the syntax first (no output means it passed), then restart the service:

```powershell
C:\Windows\System32\OpenSSH\sshd.exe -t
Restart-Service sshd
```

### 2.6 Local login test

Log in with the `sftp` command on the industrial PC (the password is not shown while typing):

```powershell
sftp sftp_leschaco@localhost
```

After logging in, type `ls`. You should **only see** folders such as `incoming`, `processed`, `failed` and `outgoing`. If you see `AppData` or `Documents`, the restriction in 2.5 is not working: **stop** and hand over to the Owner or the customer's IT. Type `exit` to leave.

**Note:** a successful local test only shows that the SFTP service works; it **does not show that it can be reached from outside**. The external connection (public address, port forwarding, firewall) is confirmed by the customer's network team.

## 3. Create the folders and give Smart Track access

Log in with **the Windows account that runs Smart Track** and double-click `sap-sftp\Setup-SapFolders.cmd` in the installation folder (by default `C:\Program Files\SmartTrackV2\sap-sftp\`; it asks for administrator rights). The script:

| Step | What it does |
|---|---|
| 1 | Checks that `sshd` is installed, running and starts automatically, and that `sshd_config` has `ChrootDirectory` |
| 2 | Checks that the firewall has an enabled inbound rule allowing TCP 22 |
| 3 | Checks whether the password of `sftp_leschaco` expires. If it does, run again with `-FixPasswordExpiry` |
| 4 | Creates any missing `incoming`, `processed`, `failed`, `outgoing` under the SFTP root (existing ones are left as they are) |
| 5 | **Gives the Smart Track account modify rights on these 4 subfolders only**; does not change the rights on the root |
| 6 | Writes a test file in each folder and deletes it |
| 7 | Prints the management commands to run next |

Parameters (when needed, run `Setup-SapFolders.ps1` directly in PowerShell): `-SftpRoot`, `-SftpUser`, `-SmartTrackUser`, `-FactoryCode`, `-FixPasswordExpiry`.

At the end the script lists anything that did not pass. Continue only when everything has passed.

The script **does not** install OpenSSH, create the account or change `sshd_config`; do those by hand following section 2.

**Do not touch the rights on the SFTP root.** Do not give `sftp_leschaco` or the Smart Track account modify rights on `C:\SFTP` or `C:\SFTP\sftp_leschaco`, or SFTP may stop accepting logins.

## 4. SFTP account rights on `incoming` and `outgoing`

After logging in with `sftp_leschaco`, Seeburger must be able to **upload** to `incoming`, and **download and delete** from `outgoing`. The script in section 3 only gives rights to the Smart Track account and **does not handle** the SFTP account. Folders created by the script inherit rights from the root, and the root's rights are restricted, so check:

```powershell
icacls C:\SFTP\sftp_leschaco\incoming
icacls C:\SFTP\sftp_leschaco\outgoing
```

Both folders must have `sftp_leschaco:(OI)(CI)(M)` or a larger right that includes it. If not, after approval add it:

```powershell
icacls C:\SFTP\sftp_leschaco\incoming /grant "sftp_leschaco:(OI)(CI)M"
icacls C:\SFTP\sftp_leschaco\outgoing /grant "sftp_leschaco:(OI)(CI)M"
```

Whether `processed` and `failed` are opened to Seeburger depends on the customer.

After logging in over SFTP, Seeburger sees the paths `/incoming` and `/outgoing`.

## 5. Turn on the import

With the Smart Track account, in a **normal PowerShell** (not as administrator), go to the installation folder and run:

```powershell
.\Manage-SmartTrack.ps1 -Kind production sap-import --factory-code F01 --folder C:\SFTP\sftp_leschaco\incoming
.\Manage-SmartTrack.ps1 -Kind production sap-import-status
```

- `processed` and `failed` default to the folders of the same name next to `incoming`; they can also be given with `--processed` and `--failed`. All three folders must already exist.
- The running backend checks every 60 seconds. A file is only read when its size and time have not changed over two checks in a row, so a new file is imported within about 2 minutes. Files that arrive while the software is closed are read after the next start.
- To turn it off: `sap-import --factory-code F01 --off` (the folder settings are kept).

Seeburger uploads to `incoming` (confirmed). The `test` folder was created for earlier tests; Smart Track does not read it.

After an import, the mappings can be seen in **SETTINGS › SAP MAPPINGS**. On the right, *PICKLIST IMPORT* shows the state, the last file imported and the last problem; *AUTOMATIC EXPORT* shows the export state and the last file written. *Last problem* `none` means everything is fine.

![SETTINGS › SAP MAPPINGS](images/manual_20261112/sap-mappings.png)

## 6. Turn on the automatic export

Run with the Smart Track account. By default the export is a CSV in History format, with four extra columns: SAP, DN, Customer and Carton extra:

```powershell
.\Manage-SmartTrack.ps1 -Kind production sap-export --factory-code F01 --folder C:\SFTP\sftp_leschaco\outgoing
.\Manage-SmartTrack.ps1 -Kind production sap-export-status
```

For custom columns, create a **CSV** template in **SETTINGS › EXPORT TEMPLATES** and add `--template "<template name>"` to the command. For a factory that uses a template, running the command again without `--template` switches back to History format. If the template is deleted or changed to Excel, the export reports an error and must be configured again.

- In History format, record times and the time in the file name use local time: `--utc-offset-minutes N`, default `480` (UTC+8), range -720 to 840, a multiple of 15. The header states the offset; record times are to the millisecond. The manual History export (.xlsx) still uses UTC.
- With a template, the template's own offset is used; `--utc-offset-minutes` applies only to History format.

- Default: after every **Unlock Batch**, the batch's records that have not been exported yet are written to one file. To export every N minutes instead, add `--every-minutes N` (1–1440).
- File name: `SmartTrack_<factory>_<batch>_<yyyyMMdd-HHmmss>.csv` (History format uses the local offset above; template format uses the template's offset). If the name already exists a sequence number is added; nothing is overwritten.
- The file is first written to a staging folder (default `sap-export-staging\<factory>` under the instance folder; can be set with `--staging`), then moved into `outgoing` in one step. The staging folder must be on **the same drive** as `outgoing`.
- Nothing is exported twice. Records are only missed if someone deletes a file from the staging folder by hand, so do not touch the staging folder.
- Smart Track **does not delete** files in `outgoing`; Seeburger collects or deletes them.
- To turn it off: `sap-export --factory-code F01 --off`.

The default export file has this header (one line, a sample exported in the test environment):

```
"Recorded (UTC+08:00)","Captured (UTC+08:00)","Factory","Product","Product Name","Batch","Barcode","Camera Score","Camera Count","Score Threshold","Expected Count","Profile Version","Result","Reasons","Reject Request Status","SAP","DN","Customer","Carton extra","Other fields (CAMERA / FIXED)","Event ID"
```

*Profile Version*, *Reasons*, *Reject Request Status* and *Event ID* are internal columns. If the customer does not want them, create a CSV template as described above.

## 7. Test

1. Prepare a test file `Picklist_TEST.csv` (UTF-8):

   ```
   SAP,DN NUMBER,CUSTOMER
   113322,TEST-DN-001,TEST CUSTOMER
   ```

2. With an SFTP client (for example WinSCP, or `put` in the `sftp` command from 2.6), log in as `sftp_leschaco` and upload it to `/incoming`. This also tests the SFTP account's upload rights. Copying it straight into `C:\SFTP\sftp_leschaco\incoming` also works, but does not test SFTP.
3. After about 2 minutes:
   - the file is in `processed`;
   - `sap-import-status` shows `mappings 1` or more and `error -`;
   - `113322` can be found in **SETTINGS › SAP MAPPINGS**.
4. Upload a file with a deliberate mistake (for example the header `SAP,DN,CUSTOMER`). It should end up in `failed`, and the `.error.txt` next to it says `error: bad_header`.
5. Scan a carton barcode (20 digits) on the Console and check that the product and batch are selected and locked automatically, and that the line under PRODUCT shows `DN TEST-DN-001 · TEST CUSTOMER`. Hovering over it shows the full SAP, DN, customer and Carton extra.

   ![DN and customer under PRODUCT](images/manual_20261112/console-dn.png)

6. Scan a few products, press STOP, then **Unlock Batch**. Within about 1 minute `SmartTrack_F01_<batch>_….csv` appears in `outgoing`. Log in over SFTP as `sftp_leschaco`; the file can be downloaded and deleted.
7. After testing: delete the test mapping in SAP MAPPINGS; before go-live, SUPER clears the commissioning scans in **SETTINGS › PRODUCTION DATA** (a backup is made first automatically).

## 8. Troubleshooting

**SFTP (following *Sftp_setup.docx* section 8)**

| Symptom | Possible cause | What to do |
|---|---|---|
| Connection refused | Service stopped or not listening on 22 | Sections 2.2 and 2.3 |
| Connection timed out | Network or firewall blocking | Section 2.3; for external problems ask the customer's network team to check routing and firewall |
| Permission denied | Wrong password, account disabled or password expired | Section 2.4. Ask the Owner before resetting the password |
| AppData or Documents visible after login | Folder restriction not working | Stop; section 2.5; hand over to the Owner or the customer's IT |
| Cannot upload or delete files | SFTP account has no rights on the folder, or the disk is full | Section 4 |
| Works locally, not from outside | External access not set up | Ask the customer's network team to check the public address, port forwarding and firewall |

**Smart Track import and export**

| Symptom | Check |
|---|---|
| `sap-import-status` shows `error incoming_unavailable` | Folder path, and the Smart Track account's rights on `incoming` (run `Setup-SapFolders.cmd` again) |
| `error move_failed` | The file is held by another program (for example SFTP is still writing it, or someone opened it in Excel). After it is closed, it is moved in the next round; it is not imported twice |
| `error rejected:<reason>` | See the `.error.txt` of the same name in `failed`; fix the file and upload it again |
| Export `error folder_unavailable` | `outgoing` or the staging folder does not exist or has no rights |
| Export `error template_missing` / `template_not_csv` | The template was deleted or changed to Excel; run `sap-export --template …` again |

The logs only contain file names, row counts and error codes, never CSV content.

## 9. To confirm with and remind the customer

Before go-live, tell Leschaco the following, to be confirmed by their IT or the person responsible for Seeburger:

1. **The upload folder is `/incoming`.** The old version read `/test`. Please confirm that Seeburger's upload job points to `/incoming`.
2. **`/outgoing` is new and Seeburger needs to collect from it.** Smart Track puts a CSV there after every Unlock Batch. Seeburger needs a new download job that **deletes or moves** the files after collecting them; Smart Track does not delete them, so otherwise files pile up and may be collected twice.
3. **Start with the default columns and file name** (section 6). Ask Leschaco to reply with any changes after receiving a sample.
4. **The picklist format must not change:** header `SAP,DN NUMBER,CUSTOMER`, UTF-8. Within one file, one SAP code may map to only one DN. If the format is wrong, **the whole file is rejected** and moved to `failed`, with a `.error.txt` next to it explaining why. The old version did not check; V2 is stricter, so someone needs to watch the `failed` folder.
5. **Picklists must arrive before production.** If no DN is found at the moment of the scan, that record has no DN or customer, and a picklist sent later **does not fill it in**. The Console shows a yellow `NO DN — recorded without DN`.
6. **SFTP password.** The old version currently fails to log in (`Permission denied (password)`), so the password has been changed or has expired. Please confirm that Seeburger can still log in. V2 does not need this password. Any future password change must be passed on to the Seeburger side.
7. **The external connection is the customer's network team's responsibility**: public address, port forwarding, firewall.
8. **Create the product for a new SAP code first.** Product code = SAP code; otherwise scanning a carton shows `Unknown SAP code` and production cannot start.
9. **Scan the 20-digit long barcode at the bottom of the carton label**, not the 13-digit EAN at the top right.
10. **Data from the old version is not migrated.** The mappings are rebuilt by Seeburger uploading picklists again; before go-live SUPER clears the commissioning data.
