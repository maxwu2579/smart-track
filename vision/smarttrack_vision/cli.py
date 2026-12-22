"""Command line: teach, bench, serve, trigger, check.

    python -m smarttrack_vision teach  sample.jpg --box X Y W H --out layout.json
    python -m smarttrack_vision bench  photos\\ --layout layout.json
    python -m smarttrack_vision serve  --layout layout.json --folder photos\\ --per-second 3
    python -m smarttrack_vision serve  --layout layout.json --webcam 0
    python -m smarttrack_vision serve  --layout layout.json --webcam 0 --trigger command
    python -m smarttrack_vision serve  --cognex 192.168.3.100 --read qr            (each picture the camera takes)
    python -m smarttrack_vision serve  --cognex 192.168.3.100 --layout layout.json --trigger command
    python -m smarttrack_vision trigger --count 10 --per-second 3     (plays Smart Track's part)
"""

from __future__ import annotations

import argparse
import csv
import logging
import os
import socket
import statistics
import sys
import time
from pathlib import Path

import cv2
import numpy as np

from .codes import CODE_TYPES
from .locate import LabelLayout, extract_digits, fixed_layout, teach
from .codes import DECODER_MODES
from .reader import CHAR_SETS, CHECK_ACTIONS, READ_MODES, DigitReader, LabelReader, ReaderOptions, read_safely
from .result_line import safe_line
from .server import ResultServer
from .sources import folder_frames, read_image, webcam_frames

log = logging.getLogger("smarttrack_vision")


def _teach(args: argparse.Namespace) -> int:
    image = read_image(Path(args.image))
    if image is None:
        print(f"cannot read {args.image}", file=sys.stderr)
        return 2
    box = tuple(args.box)
    layout = fixed_layout(box) if args.fixed else teach(image, box)
    layout.save(Path(args.out))
    row = extract_digits(image, layout)
    preview = Path(args.out).with_suffix(".preview.png")
    if row is not None:
        cv2.imencode(".png", row)[1].tofile(str(preview))
    print(f"layout saved to {args.out} (anchor={layout.anchor}); check the cut-out in {preview}")
    return 0


def _make_reader(args: argparse.Namespace) -> LabelReader:
    """The reader of the chosen mode. The digit row needs a layout (layout.json in the working folder by default)."""
    layout = args.layout or (None if args.read in ("qr", "tools") else "layout.json")
    options = ReaderOptions(
        qr_key=args.qr_key, code_type=args.code_type, dn_mask=args.dn, dn_text=args.dn_text, decoder=args.decoder,
        timeout_ms=args.timeout_ms, expect_codes=args.expect_codes, code_format=args.code_format,
        min_grade=args.min_grade, on_fail=args.on_fail, ocr_chars=args.ocr_chars, ocr_custom=args.ocr_custom,
        dot_print=args.dot_print, ocr_format=args.ocr_format, text_fields=tuple(args.text_field or ()),
        tools_file=args.tools or "")
    return LabelReader(args.read, LabelLayout.load(Path(layout)) if layout else None, options=options)


def _bench(args: argparse.Namespace) -> int:
    reader = _make_reader(args)
    rows, times = [], []
    for frame in folder_frames(Path(args.folder)):
        report = reader.read(frame.image)
        times.append(report.milliseconds)
        verdict = ("" if frame.expected is None or args.read == "qr"  # a file name holds the digits, not the QR code
                   else "RIGHT" if report.result.text == frame.expected
                   else "NO_READ" if report.result.is_no_read else "WRONG")
        rows.append([frame.name, frame.expected or "", report.result.text, report.raw_text,
                     f"{report.result.score:.2f}", report.reason, f"{report.milliseconds:.1f}", verdict])
        print(f"{frame.name:40s} {report.result.text or '(no read)':14s} score {report.result.score:6.2f}"
              f"  {report.reason:16s} {report.milliseconds:6.1f} ms  {verdict}")
    out = Path(args.folder) / "bench_report.csv"
    with out.open("w", newline="", encoding="utf-8-sig") as f:
        writer = csv.writer(f)
        writer.writerow(["file", "expected", "read", "raw", "score", "reason", "ms", "verdict"])
        writer.writerows(rows)
    known = [r for r in rows if r[1]]
    read = sum(1 for r in rows if r[2])
    print(f"\n{len(rows)} images, {read} read ({read / len(rows):.0%}), median {statistics.median(times):.1f} ms,"
          f" slowest {max(times):.1f} ms")
    if known:
        for verdict in ("RIGHT", "WRONG", "NO_READ"):
            n = sum(r[7] == verdict for r in known)
            print(f"  {verdict:8s} {n:4d}  ({n / len(known):.1%} of {len(known)} with a known number)")
    print(f"report: {out}")
    return 0


def save_preview(image: np.ndarray, folder: Path, number: int) -> Path:
    """Saves the image for Smart Track's preview as ``usb_im_<number>.jpg``.

    Smart Track pairs it with the result by the number at the end of the name
    (Camera:ImagePreview:Match=ImageNumber, field Img) and waits up to its match
    timeout for it, so it may arrive just after the result. Written under a name
    Smart Track ignores, then renamed: it never sees half a file.
    """
    final = folder / f"usb_im_{number}.jpg"
    temporary = final.with_suffix(".part")
    ok, data = cv2.imencode(".jpg", image, [cv2.IMWRITE_JPEG_QUALITY, 90])
    if not ok:
        raise RuntimeError("the image could not be encoded")
    data.tofile(str(temporary))
    os.replace(temporary, final)
    return final


def _serve(args: argparse.Namespace) -> int:
    if args.trigger == "command":
        return _serve_on_trigger(args)
    reader = _make_reader(args)
    camera = None
    if args.cognex:
        from .cognex import CognexCamera, cognex_frames

        camera = CognexCamera(args.cognex)
        frames = cognex_frames(camera)
        log.info("Cognex camera %s: each picture it takes is read (%s)", args.cognex, args.read)
    elif args.webcam is not None:
        frames = webcam_frames(args.webcam, args.per_second)
    else:
        frames = folder_frames(Path(args.folder), args.per_second, repeat=args.repeat)
    image_folder = Path(args.image_folder) if args.image_folder else None
    server = ResultServer(args.host, args.port).start()
    try:
        for frame in frames:
            # Each picture gets a result, whatever goes wrong in reading it: the reader never stops for one bottle.
            report = read_safely(reader, frame.image, {"Img": str(frame.number)})
            line, fitted = safe_line(report.result)
            sent = server.send(line)  # first: the result decides the reject, the image is only shown
            if fitted:
                log.warning("Img=%d %s", frame.number, fitted)
            log.info("Img=%d %s %s %.1f ms%s", frame.number, report.reason, line.decode().strip(),
                     report.milliseconds, "" if sent else "  (not sent: Smart Track not connected)")
            if image_folder is not None:
                try:
                    save_preview(frame.image, image_folder, frame.number)
                except Exception:  # the preview is only shown: never the end of the reader
                    log.exception("Img=%d: the preview picture could not be saved", frame.number)
    except KeyboardInterrupt:
        pass
    finally:
        server.close()
        if camera is not None:
            camera.close()
    return 0


def _serve_on_trigger(args: argparse.Namespace) -> int:
    from .trigger import FolderGrabber, TriggerService, WebcamGrabber

    reader = _make_reader(args)
    if args.cognex:
        from .cognex import CognexCamera, CognexGrabber

        grabber = CognexGrabber(CognexCamera(args.cognex))
    elif args.webcam is not None:
        grabber = WebcamGrabber(args.webcam)
    else:
        grabber = FolderGrabber(Path(args.folder))
    image_folder = Path(args.image_folder) if args.image_folder else None

    def preview(outcome) -> None:
        if image_folder is not None and outcome.image is not None:
            save_preview(outcome.image, image_folder, outcome.number)

    server: ResultServer | None = None
    service = TriggerService(grabber, reader, lambda line: server.send(line),
                             latency=args.latency_ms / 1000, window=args.window_ms / 1000, on_result=preview)
    server = ResultServer(args.host, args.port, on_line=service.on_line)
    service.start()
    server.start()
    log.info("Trigger mode: one result per TRIGGER line")
    try:
        while True:
            time.sleep(1)
    except KeyboardInterrupt:
        pass
    finally:
        server.close()
        service.close()
        grabber.close()
    return 0


def _trigger(args: argparse.Namespace) -> int:
    """Plays Smart Track's part: sends triggers, checks one answer per trigger with the same Seq."""
    with socket.create_connection((args.host, args.port), timeout=5) as connection:
        replies = connection.makefile("rb")
        times, missing = [], 0
        for seq in range(1, args.count + 1):
            if args.per_second > 0 and seq > 1:
                time.sleep(1 / args.per_second)
            start = time.perf_counter()
            connection.sendall(f"TRIGGER;Seq={seq}\n".encode())
            try:
                line = replies.readline().decode("ascii").strip()
            except (TimeoutError, socket.timeout):
                print(f"Seq={seq}: no answer within 5 s")
                missing += 1
                continue
            ms = (time.perf_counter() - start) * 1000
            times.append(ms)
            fields = dict(f.split("=", 1) for f in line.split(";") if "=" in f)
            mark = "" if fields.get("Seq") == str(seq) else f"  WRONG Seq (expected {seq})"
            print(f"Seq={seq:<4d} {line}  {ms:6.1f} ms{mark}")
    if times:
        print(f"\n{len(times)} answers, {missing} missing; trigger to answer: median"
              f" {statistics.median(times):.1f} ms, slowest {max(times):.1f} ms")
    return 0 if missing == 0 else 1


def _check(args: argparse.Namespace) -> int:
    from .check import list_cameras, measure_reading, probe, verdict

    cameras = list_cameras()
    if not cameras:
        print("No camera found.")
        return 1
    for index, width, height in cameras:
        print(f"camera {index}: {width}x{height}")
    index = args.camera if args.camera is not None else cameras[0][0]
    facts = probe(index)
    exposure = "not reported" if facts.exposure_ms is None else f"{facts.exposure_ms:.1f} ms"
    print(f"\ncamera {index}: {facts.width}x{facts.height}, {facts.frames_per_second} images/s,"
          f" exposure {exposure}, settable: {'yes' if facts.exposure_settable else 'no'}")
    stats = None
    if args.layout:
        reader = DigitReader(LabelLayout.load(Path(args.layout)))
        print(f"Hold a label under camera {index} for {args.seconds:.0f} s ...")
        stats = measure_reading((f.image for f in webcam_frames(index, per_second=30)), reader, args.seconds)
    print()
    for line in verdict(facts, stats):
        print(" -", line)
    return 0


def _selfcheck(args: argparse.Namespace) -> int:
    """Loads the OCR engine and reads one blank image: proves a packaged reader has its models and libraries."""
    import numpy as np
    from rapidocr_onnxruntime import RapidOCR

    import cv2

    RapidOCR()(np.full((48, 160, 3), 255, dtype=np.uint8))
    from .qr import decode_qr

    decode_qr(np.full((48, 160, 3), 255, dtype=np.uint8))  # the QR code decoder is packaged too
    print(f"selfcheck ok (opencv {cv2.__version__})")
    return 0


def _try(args: argparse.Namespace) -> int:
    """The reading tools on one picture, as JSON on stdout (Smart Track's Reading tools editor: Try)."""
    import json

    def say(answer: dict) -> None:
        sys.stdout.write(json.dumps(answer, ensure_ascii=False) + "\n")

    try:
        reader = LabelReader("tools", options=ReaderOptions(tools_file=args.tools, decoder=args.decoder,
                                                            timeout_ms=args.timeout_ms, min_grade=args.min_grade))
        image = read_image(Path(args.image))
        if image is None:
            raise ValueError(f"the picture cannot be read: {args.image}")
        results, milliseconds = reader.try_tools(image)
    except (ValueError, OSError) as error:
        say({"ok": False, "error": str(error)})
        return 2
    from .tools import check_text

    say({"ok": True, "check": check_text(results), "milliseconds": round(milliseconds, 1),
         "picture": {"width": int(image.shape[1]), "height": int(image.shape[0])},
         "tools": [{"name": r.tool.name, "value": r.value, "passed": r.ok, "problem": r.problem, "grade": r.grade,
                    "info": r.info, "barcode": r.tool.barcode} for r in results]})
    return 0


def _read_options(p: argparse.ArgumentParser) -> None:
    p.add_argument("--read", choices=READ_MODES, default="ocr",
                   help="ocr: the digit row is the barcode; qr: a code (--code-type) is the barcode; both: the digit"
                        " row. With qr and both every code found is also sent as a field (QR, DataMatrix, Code128...)")
    p.add_argument("--code-type", choices=CODE_TYPES, default="qr",
                   help="with --read qr: the type of the code used as the barcode (any: the first code found)")
    p.add_argument("--qr-key", default="", metavar="NAME",
                   help="with --read qr: use only this parameter of the web address in the code (e.g. t);"
                        " default: the whole content")
    p.add_argument("--dn", default="", metavar="MASK",
                   help="with --read qr or both: find the label's DN number in the codes, e.g. S###########"
                        " (# digit, @ letter, * any character); sent as the fields LabelDN and LabelDNFrom")
    p.add_argument("--dn-text", action="store_true",
                   help="also look for the DN in the printed text when no code holds it (0.2 to 0.4 s a picture)")
    p.add_argument("--tools", metavar="FILE",
                   help="with --read tools: the reading tools file (boxes drawn on a picture in Smart Track)")
    p.add_argument("--decoder", choices=DECODER_MODES, default="balanced",
                   help="fast: one pass; balanced: also at twice the size; aggressive: also with contrast, sharpening,"
                        " denoising and other thresholds (codes found only so are graded 2 at most)")
    p.add_argument("--timeout-ms", type=int, default=0,
                   help="stop trying more decoding passes after this long (0 = no limit; the first pass always runs)")
    p.add_argument("--expect-codes", type=int, default=0, help="check: at least this many codes (0 = no check)")
    p.add_argument("--code-format", default="", metavar="MASK",
                   help="check (--read qr): the barcode is of this form, e.g. #################### (20 digits)")
    p.add_argument("--min-grade", type=int, default=0,
                   help="check: print quality grade (0-4, an estimate) at least this (0 = no check)")
    p.add_argument("--on-fail", choices=CHECK_ACTIONS, default="record",
                   help="a failed check: record (the field Check says why) or reject (also a no-read)")
    p.add_argument("--ocr-chars", choices=[*CHAR_SETS, "custom"], default="digits",
                   help="the characters the text row may hold")
    p.add_argument("--ocr-custom", default="", metavar="CHARS", help="with --ocr-chars custom: these characters")
    p.add_argument("--dot-print", action="store_true", help="the text is dot printed (ink jet): join the dots first")
    p.add_argument("--ocr-format", default="", metavar="MASK",
                   help="check (--read ocr or both): the text row is of this form, e.g. THA#######")
    p.add_argument("--text-field", action="append", metavar="NAME=MASK",
                   help="find this in the printed text of the whole picture and send it as a field, e.g."
                        " Batch=####### (4 at most; 0.2 to 0.4 s a picture; a text field not found fails the check)")


def main(argv: list[str] | None = None) -> int:
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(message)s")
    parser = argparse.ArgumentParser(prog="smarttrack_vision", description="USB camera reader for Smart Track")
    sub = parser.add_subparsers(dest="command", required=True)

    p = sub.add_parser("teach", help="learn where the digit row is from one sample image")
    p.add_argument("image")
    p.add_argument("--box", type=int, nargs=4, metavar=("X", "Y", "W", "H"), required=True,
                   help="the digit row in the sample image, upright")
    p.add_argument("--fixed", action="store_true", help="fixed place in the image instead of following the QR code")
    p.add_argument("--out", default="layout.json")
    p.set_defaults(run=_teach)

    p = sub.add_parser("bench", help="read every photo of a folder and report")
    p.add_argument("folder")
    p.add_argument("--layout", help="the taught digit row (default layout.json; not needed with --read qr)")
    _read_options(p)
    p.set_defaults(run=_bench)

    p = sub.add_parser("serve", help="act as the camera for Smart Track (TCP, SICK result format)")
    p.add_argument("--layout", help="the taught digit row (default layout.json; not needed with --read qr)")
    src = p.add_mutually_exclusive_group(required=True)
    src.add_argument("--folder", help="pretend camera: the photos of this folder")
    src.add_argument("--webcam", type=int, help="webcam index (desk tests only)")
    src.add_argument("--cognex", metavar="IP", help="Cognex In-Sight camera at this address (FTP + Native Mode)")
    _read_options(p)
    p.add_argument("--per-second", type=float, default=3.0)
    p.add_argument("--repeat", action="store_true", help="loop over the folder")
    p.add_argument("--host", default="127.0.0.1")
    p.add_argument("--port", type=int, default=2111)
    p.add_argument("--image-folder", help="also save each image here for Smart Track's preview")
    p.add_argument("--trigger", choices=["timer", "camera", "command"], default="timer",
                   help="timer: a result every 1/per-second s (tests); camera (same as timer with --cognex): a result"
                        " for each picture the Cognex camera takes by itself; command: one result per TRIGGER line"
                        " from Smart Track (production)")
    p.add_argument("--latency-ms", type=float, default=0.0,
                   help="trigger mode: use the first image arriving this long after the trigger (camera delay)")
    p.add_argument("--window-ms", type=float, default=150.0,
                   help="trigger mode: no image within this time after that is a no-read")
    p.set_defaults(run=_serve)

    p = sub.add_parser("trigger", help="test: send triggers to a running 'serve --trigger command'")
    p.add_argument("--host", default="127.0.0.1")
    p.add_argument("--port", type=int, default=2111)
    p.add_argument("--count", type=int, default=10)
    p.add_argument("--per-second", type=float, default=3.0)
    p.set_defaults(run=_trigger)

    p = sub.add_parser("check", help="what a plugged-in camera can do, and how well it reads")
    p.add_argument("--camera", type=int, help="camera index (default: the first one found)")
    p.add_argument("--layout", help="with a taught layout: also read labels held in front of the camera")
    p.add_argument("--seconds", type=float, default=10.0)
    p.set_defaults(run=_check)

    p = sub.add_parser("try", help="the reading tools on one picture, as JSON (Smart Track's Reading tools editor)")
    p.add_argument("image")
    p.add_argument("--tools", required=True, metavar="FILE")
    p.add_argument("--decoder", choices=DECODER_MODES, default="balanced")
    p.add_argument("--timeout-ms", type=int, default=0)
    p.add_argument("--min-grade", type=int, default=0)
    p.set_defaults(run=_try)

    p = sub.add_parser("selfcheck", help="load the OCR engine once (checks a packaged reader)")
    p.set_defaults(run=_selfcheck)

    args = parser.parse_args(argv)
    return args.run(args)
