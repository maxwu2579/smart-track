"""Owner-only tool: machine lock codes (STML-...) for Smart Track's machine lock (D240 of the FUKA PLC).

Signs with the Owner's existing Ed25519 private key (%USERPROFILE%\\SmartTrackLicense\\license_private_key.pem, the key of
the Smart Track licence tool, encrypted with its passphrase). The private key never leaves that folder and is never
printed; only metadata of each code is appended to machine_lock_issued.csv there.

The format must match client/SmartTrack.ClientCore/Machine/MachineLock.cs:
    payload  = >B 8s B I H : version 1, machine (8 bytes), kind (1 until, 2 permanent),
               issued (minutes since 2026-01-01 UTC), last day (days since 2026-01-01; 0xFFFF permanent)
    signed   = b"SmartTrackV2.MachineLock.v1\\n" + payload
    code     = "STML-" + base32(payload + signature) in groups of 8
"""
import argparse
import base64
import csv
import getpass
import hmac
import os
import re
import struct
import sys
from datetime import UTC, date, datetime, timedelta
from pathlib import Path

from cryptography.exceptions import InvalidSignature
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey, Ed25519PublicKey

# The repository (no private key may be kept in it); none for the portable .exe, which runs from its own temporary folder.
REPO = None if getattr(sys, "frozen", False) else Path(__file__).resolve().parents[1]
PUBLIC_KEY = base64.b64decode("TGbQuBuXZ7ODHY3DZDKl0D7e2RiEzihtlv4MZRHrwSY=")
DOMAIN = b"SmartTrackV2.MachineLock.v1\n"
EPOCH = date(2026, 1, 1)
UNTIL, PERMANENT = 1, 2
NO_END = 0xFFFF


class ToolError(Exception):
    """Fixed user-facing errors; never includes private key material."""


def parse_machine(value: str) -> bytes:
    text = value.strip()
    if not re.fullmatch(r"(?:[0-9A-Fa-f]{16}|[0-9A-Fa-f]{4}(?:-[0-9A-Fa-f]{4}){3})", text):
        raise ToolError("Machine ID 格式不对，应为 XXXX-XXXX-XXXX-XXXX（在 Smart Track 的 Licence 窗口里复制）。")
    return bytes.fromhex(text.replace("-", ""))


def format_machine(machine: bytes) -> str:
    value = machine.hex().upper()
    return "-".join(value[i:i + 4] for i in range(0, 16, 4))


def payload_of(machine: bytes, kind: int, until: date | None, issued: datetime) -> bytes:
    minutes = int((issued - datetime(2026, 1, 1, tzinfo=UTC)).total_seconds() // 60)
    if kind == PERMANENT:
        last = NO_END
    else:
        if until is None:
            raise ToolError("请输入到期日。")
        last = (until - EPOCH).days
        if not 0 <= last < NO_END:
            raise ToolError("到期日不正确。")
    return struct.pack(">B8sBIH", 1, machine, kind, minutes, last)


def format_code(payload: bytes, signature: bytes) -> str:
    encoded = base64.b32encode(payload + signature).decode("ascii")
    return "STML-" + "-".join(encoded[i:i + 8] for i in range(0, len(encoded), 8))


def issue_code(private: Ed25519PrivateKey, machine: bytes, kind: int, until: date | None, now: datetime) -> str:
    payload = payload_of(machine, kind, until, now)
    return format_code(payload, private.sign(DOMAIN + payload))


def read_code(text: str) -> tuple[bytes, int, datetime, date | None]:
    compact = "".join(c for c in text.upper() if c != "-" and not c.isspace())
    if not compact.startswith("STML") or len(compact) != 132:
        raise ToolError("这不是机器锁码（应以 STML 开头）。")
    try:
        raw = base64.b32decode(compact[4:])
    except ValueError:
        raise ToolError("机器锁码里有不正确的字符。") from None
    payload, signature = raw[:16], raw[16:]
    try:
        Ed25519PublicKey.from_public_bytes(PUBLIC_KEY).verify(signature, DOMAIN + payload)
    except InvalidSignature:
        raise ToolError("签名无效：这个码不是用你的私钥生成的，或者抄错了。") from None
    version, machine, kind, minutes, last = struct.unpack(">B8sBIH", payload)
    if version != 1 or kind not in (UNTIL, PERMANENT):
        raise ToolError("机器锁码的版本不认识。")
    issued = datetime(2026, 1, 1, tzinfo=UTC) + timedelta(minutes=minutes)
    return machine, kind, issued, None if kind == PERMANENT else EPOCH + timedelta(days=last)


def program_directory() -> Path:
    """The folder of this tool: of the .exe when built as one (portable, e.g. on a USB drive), else of this script."""
    return Path(sys.executable if getattr(sys, "frozen", False) else __file__).resolve().parent


def private_directory() -> Path:
    # A SmartTrackLicense folder beside the tool (the portable copy on a USB drive) comes first, then the user's own.
    beside = program_directory() / "SmartTrackLicense"
    root = Path(os.environ.get("USERPROFILE") or Path.home()).resolve()
    directory = (beside if (beside / "license_private_key.pem").is_file() else root / "SmartTrackLicense").resolve()
    if REPO is not None and directory.is_relative_to(REPO.resolve()):
        raise ToolError("私钥目录不能位于仓库内。")
    return directory


def load_private() -> Ed25519PrivateKey:
    path = private_directory() / "license_private_key.pem"
    if not path.is_file():
        raise ToolError(f"找不到私钥文件 {path}。请从备份恢复整个 SmartTrackLicense 文件夹。")
    phrase = getpass.getpass("私钥口令（输入时不显示）：")
    try:
        private = serialization.load_pem_private_key(path.read_bytes(), password=phrase.encode("utf-8"))
    except (ValueError, TypeError):
        raise ToolError("口令不正确，或私钥文件已损坏。") from None
    if not isinstance(private, Ed25519PrivateKey):
        raise ToolError("私钥类型不正确。")
    public = private.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
    if not hmac.compare_digest(public, PUBLIC_KEY):
        raise ToolError("这把私钥和 Smart Track 里的公钥不配对，不能用。")
    return private


def init_command() -> None:
    """A new key pair: the private key encrypted with the Owner's passphrase in %USERPROFILE%/SmartTrackLicense, the
    public key (not secret) printed and written beside it, for MachineLock.cs and PUBLIC_KEY above."""
    root = Path(os.environ.get("USERPROFILE") or Path.home()).resolve()
    directory = (root / "SmartTrackLicense").resolve()
    if REPO is not None and directory.is_relative_to(REPO.resolve()):
        raise ToolError("私钥目录不能位于仓库内。")
    path = directory / "license_private_key.pem"
    if path.exists():
        raise ToolError(f"已经有私钥 {path}，不会覆盖。要换新的，请先把 SmartTrackLicense 文件夹改名。")
    print("=== 新建 Smart Track 私钥 ===")
    print("口令至少 12 个字符，输入时屏幕上不显示。请记住它：口令丢了就不能再发授权码。")
    phrase = getpass.getpass("新口令：")
    if len(phrase) < 12:
        raise ToolError("口令至少要 12 个字符。什么都没有生成。")
    if getpass.getpass("再输入一次：") != phrase:
        raise ToolError("两次输入的口令不一样。什么都没有生成。")
    private = Ed25519PrivateKey.generate()
    pem = private.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8,
                                serialization.BestAvailableEncryption(phrase.encode("utf-8")))
    directory.mkdir(parents=True, exist_ok=True)
    with path.open("xb") as stream:
        stream.write(pem)
    # The key just written opens with the passphrase (a check, before anything else depends on it).
    reopened = serialization.load_pem_private_key(path.read_bytes(), password=phrase.encode("utf-8"))
    public = base64.b64encode(reopened.public_key().public_bytes(serialization.Encoding.Raw,
                                                                 serialization.PublicFormat.Raw)).decode("ascii")
    (directory / "license_public_key.txt").write_text(public + chr(10), encoding="ascii")
    print()
    print(f"完成。私钥：{path}")
    print(f"公钥（可以公开）：{public}")
    print("请把整个 SmartTrackLicense 文件夹备份到 U 盘。")


def log_issued(machine: bytes, kind: int, until: date | None, now: datetime, note: str) -> None:
    """Metadata only: never the code itself, never key material."""
    path = private_directory() / "machine_lock_issued.csv"
    new = not path.exists()
    with path.open("a", newline="", encoding="utf-8-sig") as stream:
        writer = csv.writer(stream)
        if new:
            writer.writerow(["issued_at_utc", "machine_id", "kind", "last_day", "note"])
        writer.writerow([now.isoformat(), format_machine(machine), "permanent" if kind == PERMANENT else "until",
                         "" if until is None else until.isoformat(), note.replace("\r", " ").replace("\n", " ")[:200]])


def issue_command(machine_text: str, permanent: bool, until_text: str | None, note: str) -> None:
    machine = parse_machine(machine_text)
    until = None
    if not permanent:
        try:
            until = date.fromisoformat((until_text or "").strip())
        except ValueError:
            raise ToolError("日期格式不对，请写成 2027-06-30 这样。") from None
        if until < datetime.now().date():
            raise ToolError("到期日已经过去了。")
    private = load_private()
    now = datetime.now(UTC)
    code = issue_code(private, machine, PERMANENT if permanent else UNTIL, until, now)
    read_code(code)
    log_issued(machine, PERMANENT if permanent else UNTIL, until, now, note)
    print()
    print("Machine ID：", format_machine(machine))
    print("内容：", "永久解锁" if permanent else f"可以用到 {until.isoformat()}（这一天是最后一天）")
    print()
    print("把下面整段解锁码发给客户（复制时包括 STML 开头）：")
    print()
    print(code)
    print()


def verify_command(text: str) -> None:
    machine, kind, issued, until = read_code(text)
    print("签名有效。")
    print("Machine ID：", format_machine(machine))
    print("内容：", "永久解锁" if kind == PERMANENT else f"可以用到 {until.isoformat()}")
    print("生成时间（UTC）：", issued.strftime("%Y-%m-%d %H:%M"))


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Smart Track 机器锁解锁码工具（只在你自己的电脑上用）")
    commands = parser.add_subparsers(dest="command")
    issue = commands.add_parser("issue", help="生成解锁码")
    issue.add_argument("--machine", required=True)
    issue.add_argument("--until", help="最后一天，例如 2027-06-30")
    issue.add_argument("--permanent", action="store_true")
    issue.add_argument("--note", default="")
    commands.add_parser("init", help="新建私钥（只在换钥匙时用）")
    verify = commands.add_parser("verify", help="检查一个解锁码")
    verify.add_argument("code")
    args = parser.parse_args(argv)
    try:
        if args.command == "init":
            init_command()
        elif args.command == "issue":
            issue_command(args.machine, args.permanent, args.until, args.note)
        elif args.command == "verify":
            verify_command(args.code)
        else:
            print("=== Smart Track 机器锁解锁码 ===")
            print()
            machine = input("客户的 Machine ID（Smart Track 的 Licence 窗口里显示）：").strip()
            parse_machine(machine)
            choice = input("1 = 用到某一天    2 = 永久解锁（已付清）    请选 1 或 2：").strip()
            if choice not in ("1", "2"):
                raise ToolError("请输入 1 或 2。")
            until = None
            if choice == "1":
                until = input("最后一天（例如 2027-06-30）：").strip()
            note = input("备注，例如客户名称（可留空）：")
            issue_command(machine, choice == "2", until, note)
    except (ToolError, OSError, UnicodeError, EOFError, KeyboardInterrupt):
        error = sys.exc_info()[1]
        print(str(error) if isinstance(error, ToolError) else "操作未完成，请检查文件权限与输入。", file=sys.stderr)
        return 1
    return 0


def console_utf8() -> None:
    """Chinese text in a plain console window (the .exe is started by a double click, without chcp 65001)."""
    if sys.platform == "win32":
        try:
            import ctypes
            ctypes.windll.kernel32.SetConsoleOutputCP(65001)
            ctypes.windll.kernel32.SetConsoleCP(65001)
            sys.stdout.reconfigure(encoding="utf-8")
            sys.stderr.reconfigure(encoding="utf-8")
            sys.stdin.reconfigure(encoding="utf-8")
        except (AttributeError, OSError, ValueError):
            pass


if __name__ == "__main__":
    console_utf8()
    code = main()
    if getattr(sys, "frozen", False) and len(sys.argv) == 1:
        try:
            input(chr(10) + "按回车键关闭窗口。")
        except EOFError:
            pass
    raise SystemExit(code)
