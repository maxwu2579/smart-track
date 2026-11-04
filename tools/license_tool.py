"""Owner-only offline license tool. Private keys must stay outside the repository."""
import argparse
import base64
import binascii
import csv
import getpass
import hmac
import os
import re
import struct
import sys
from datetime import UTC, datetime, timedelta
from pathlib import Path

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "backend"))
from app.domain import license as rules  # noqa: E402

PUBLIC_PATH = REPO / "backend" / "app" / "domain" / "license_public_key.py"
PUBLIC_HEADER = "# Written only by the Owner's license tool (step 5); do not edit by hand.\n"
PUBLIC_FORMAT = re.compile(
    r"\A# Written only by the Owner's license tool \(step 5\); do not edit by hand\.\n"
    r"LICENSE_PUBLIC_KEY: str \| None = (None|\"[A-Za-z0-9+/]{43}=\")\n\Z"
)
DURATIONS = {"3d": 3, "1w": 7, "1m": 30, "1y": 365}


class ToolError(Exception):
    """Fixed user-facing errors; never includes private key material."""


def read_public(source: str) -> bytes | None:
    match = PUBLIC_FORMAT.fullmatch(source)
    if match is None:
        raise ToolError("公钥文件格式不符合预期，未进行修改。")
    value = match.group(1)
    if value == "None":
        return None
    try:
        raw = base64.b64decode(value[1:-1], validate=True)
        if len(raw) != 32 or base64.b64encode(raw).decode("ascii") != value[1:-1]:
            raise ValueError()
        return raw
    except (ValueError, binascii.Error):
        raise ToolError("公钥文件格式不符合预期，未进行修改。") from None


def rewrite_public(source: str, public_key: bytes, *, replace: bool = False) -> str:
    """Return new file contents only when the original is the expected template."""
    previous = read_public(source)
    if previous is not None and not replace:
        raise ToolError("公钥已配置；只有明确指定 --replace-public-key 才能更换。")
    if not isinstance(public_key, bytes) or len(public_key) != 32:
        raise ToolError("公钥格式不正确。")
    encoded = base64.b64encode(public_key).decode("ascii")
    return PUBLIC_HEADER + f'LICENSE_PUBLIC_KEY: str | None = "{encoded}"\n'


def validate_init_target(private_path: Path, source: str, *, replace: bool = False) -> None:
    """Check preconditions without creating or replacing any key."""
    if private_path.exists():
        raise ToolError("私钥文件已存在，拒绝重新生成：更换密钥会使过去发出的授权码和已安装电脑全部失效。")
    previous = read_public(source)
    if previous is not None and not replace:
        raise ToolError("公钥已配置；只有明确指定 --replace-public-key 才能更换。")


def private_directory() -> Path:
    root = Path(os.environ.get("USERPROFILE") or Path.home()).resolve()
    directory = (root / "SmartTrackLicense").resolve()
    if directory.is_relative_to(REPO.resolve()):
        raise ToolError("私钥目录不能位于仓库内。")
    return directory


def parse_machine(value: str) -> bytes:
    if not re.fullmatch(r"(?:[0-9A-Fa-f]{16}|[0-9A-Fa-f]{4}(?:-[0-9A-Fa-f]{4}){3})", value):
        raise ToolError("Machine ID 格式不正确。")
    return bytes.fromhex(value.replace("-", ""))


def public_bytes(private: Ed25519PrivateKey) -> bytes:
    return private.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)


def issue_code(private: Ed25519PrivateKey, machine: bytes, duration_days: int, now: datetime) -> tuple[str, bytes]:
    """Build and sign a license using the backend's format and domain separator."""
    if len(machine) != 8 or duration_days not in rules.DURATIONS or now.tzinfo is None:
        raise ToolError("Machine ID、时长或时间不正确。")
    day = (now.astimezone(UTC).date() - rules.EPOCH).days
    if not 0 <= day <= 65535:
        raise ToolError("当前日期超出授权码支持的范围。")
    key_id = os.urandom(8)
    payload = struct.pack(">B8s8sHH", 1, key_id, machine, day, duration_days)
    signature = private.sign(rules.LICENSE_DOMAIN + payload)
    return rules.format_key(payload, signature), key_id


def append_issued(path: Path, now: datetime, machine: bytes, duration_days: int, key_id: bytes, note: str) -> None:
    """Record metadata only. The full code and the private key are never written."""
    path.parent.mkdir(parents=True, exist_ok=True)
    needs_header = not path.exists() or path.stat().st_size == 0
    with path.open("a", encoding="utf-8-sig", newline="") as stream:
        writer = csv.writer(stream)
        if needs_header:
            writer.writerow(["issued_at_utc", "machine_id", "duration_days", "key_id", "note"])
        writer.writerow([now.astimezone(UTC).isoformat(), rules.format_machine_id(machine), duration_days, key_id.hex(), note])


def init_command(replace: bool) -> None:
    directory = private_directory()
    private_path = directory / "license_private_key.pem"
    source = PUBLIC_PATH.read_text(encoding="utf-8")
    validate_init_target(private_path, source, replace=replace)
    first = getpass.getpass("设置私钥口令：")
    second = getpass.getpass("再次输入口令：")
    if first != second or len(first) < 12:
        raise ToolError("两次口令必须相同，且至少 12 个字符。")
    directory.mkdir(parents=True, exist_ok=True)
    # Recheck after directory creation: refuse junctions or a concurrent private key.
    directory = private_directory()
    private_path = directory / "license_private_key.pem"
    validate_init_target(private_path, source, replace=replace)
    private = Ed25519PrivateKey.generate()
    encrypted = private.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8,
                                      serialization.BestAvailableEncryption(first.encode("utf-8")))
    replacement = rewrite_public(source, public_bytes(private), replace=replace)
    try:
        with private_path.open("xb") as stream:
            stream.write(encrypted)
    except FileExistsError:
        raise ToolError("私钥文件已存在，拒绝重新生成：更换密钥会使过去发出的授权码和已安装电脑全部失效。") from None
    try:
        if PUBLIC_PATH.read_text(encoding="utf-8") != source:
            raise ToolError("公钥文件已被其他操作修改；私钥已保存，请保留并联系维护人员。")
        temporary = PUBLIC_PATH.with_name(PUBLIC_PATH.name + "." + os.urandom(8).hex() + ".tmp")
        try:
            with temporary.open("x", encoding="utf-8", newline="\n") as stream:
                stream.write(replacement)
            os.replace(temporary, PUBLIC_PATH)
        finally:
            temporary.unlink(missing_ok=True)
    except OSError:
        raise ToolError("公钥未能写入；私钥已保存，请保留并联系维护人员。") from None
    print("请把 %USERPROFILE%\\SmartTrackLicense\\ 整个文件夹备份到安全位置（例如加密 U 盘），并记住口令。")
    print("私钥或口令丢失后，不能再为已安装的电脑发授权码。重新打包后，新安装的电脑才认这个公钥。")


def issue_command(machine_text: str, duration: str, note: str) -> None:
    machine = parse_machine(machine_text)
    directory = private_directory()
    private_path = directory / "license_private_key.pem"
    if private_path.resolve().is_relative_to(REPO.resolve()):
        raise ToolError("私钥文件不能位于仓库内。")
    if not private_path.is_file():
        raise ToolError("找不到私钥文件；请在 Owner 的电脑上先完成初始化。")
    configured = read_public(PUBLIC_PATH.read_text(encoding="utf-8"))
    phrase = getpass.getpass("私钥口令：")
    try:
        private = serialization.load_pem_private_key(private_path.read_bytes(), password=phrase.encode("utf-8"))
    except (ValueError, TypeError, OSError):
        raise ToolError("无法读取私钥或口令不正确。") from None
    if not isinstance(private, Ed25519PrivateKey):
        raise ToolError("私钥类型不正确。")
    if configured is None or not hmac.compare_digest(configured, public_bytes(private)):
        print("警告：私钥与仓库当前公钥不一致，该电脑可能无法验证此授权码。")
        if input("输入 yes 才继续：").strip() != "yes":
            raise ToolError("已取消。")
    now = datetime.now(UTC)
    days = DURATIONS[duration]
    key, key_id = issue_code(private, machine, days, now)
    append_issued(directory / "issued.csv", now, machine, days, key_id, note)
    print("授权码：", key)
    print("Machine ID：", rules.format_machine_id(machine))
    print("时长：", days, "天")
    print("须在", (now.date() + timedelta(days=14)).isoformat(), "之前输入。")


def verify_command(value: str, machine_text: str | None) -> None:
    configured = read_public(PUBLIC_PATH.read_text(encoding="utf-8"))
    if configured is None:
        raise ToolError("仓库中未配置公钥。")
    try:
        key = rules.parse_key(value)
    except rules.InvalidLicenseKey:
        raise ToolError("授权码格式不正确。") from None
    if not rules.verify_key(key, configured):
        raise ToolError("授权码签名无效。")
    if machine_text is not None and parse_machine(machine_text) != key.machine:
        raise ToolError("授权码不属于指定的 Machine ID。")
    print("签名有效。")
    print("Machine ID：", rules.format_machine_id(key.machine))
    print("时长：", key.duration_days, "天")
    print("生成日期：", key.issued_date.isoformat())
    print("key_id：", key.key_id.hex())


def reencrypt_private(pem: bytes, old_phrase: str, new_phrase: str) -> bytes:
    """The same private key under a new passphrase: issued keys and installed computers are unaffected."""
    if len(new_phrase) < 12:
        raise ToolError("新口令至少 12 个字符。")
    try:
        private = serialization.load_pem_private_key(pem, password=old_phrase.encode("utf-8"))
    except (ValueError, TypeError):
        raise ToolError("无法读取私钥或口令不正确。") from None
    if not isinstance(private, Ed25519PrivateKey):
        raise ToolError("私钥类型不正确。")
    return private.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8,
                                 serialization.BestAvailableEncryption(new_phrase.encode("utf-8")))


def change_passphrase_command() -> None:
    private_path = private_directory() / "license_private_key.pem"
    if private_path.resolve().is_relative_to(REPO.resolve()):
        raise ToolError("私钥文件不能位于仓库内。")
    if not private_path.is_file():
        raise ToolError("找不到私钥文件；请先运行 init。")
    old_phrase = getpass.getpass("当前口令：")
    first = getpass.getpass("新口令：")
    second = getpass.getpass("再次输入新口令：")
    if first != second:
        raise ToolError("两次输入的新口令不同。")
    encrypted = reencrypt_private(private_path.read_bytes(), old_phrase, first)
    temporary = private_path.with_name(private_path.name + "." + os.urandom(8).hex() + ".tmp")
    try:
        with temporary.open("xb") as stream:
            stream.write(encrypted)
        os.replace(temporary, private_path)
    finally:
        temporary.unlink(missing_ok=True)
    print("口令已更换。密钥本身没有变：已发出的授权码和已安装的电脑都不受影响。")
    print("以前备份的私钥文件仍然用旧口令打开；请重新备份 %USERPROFILE%\\SmartTrackLicense\\。")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Smart Track 离线授权码工具（仅 Owner 电脑使用）")
    commands = parser.add_subparsers(dest="command")
    init = commands.add_parser("init", help="初始化密钥对")
    init.add_argument("--replace-public-key", action="store_true")
    issue = commands.add_parser("issue", help="生成授权码")
    issue.add_argument("--machine", required=True)
    issue.add_argument("--duration", required=True, choices=list(DURATIONS))
    issue.add_argument("--note", default="")
    commands.add_parser("change-passphrase", help="更换私钥口令（密钥不变）")
    verify = commands.add_parser("verify", help="验证授权码")
    verify.add_argument("key")
    verify.add_argument("--machine")
    args = parser.parse_args(argv)
    try:
        if args.command == "init":
            init_command(args.replace_public_key)
        elif args.command == "change-passphrase":
            change_passphrase_command()
        elif args.command == "verify":
            verify_command(args.key, args.machine)
        elif args.command == "issue":
            issue_command(args.machine, args.duration, args.note)
        else:
            machine = input("Machine ID：").strip()
            choice = input("时长（1 = 3 天，2 = 1 周，3 = 1 月，4 = 1 年）：").strip()
            choices = {"1": "3d", "2": "1w", "3": "1m", "4": "1y"}
            if choice not in choices:
                raise ToolError("时长选择不正确。")
            note = input("备注（可留空）：")
            issue_command(machine, choices[choice], note)
    except (ToolError, OSError, UnicodeError, EOFError, KeyboardInterrupt):
        error = sys.exc_info()[1]
        print(str(error) if isinstance(error, ToolError) else "操作未完成，请检查文件权限与输入。", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
