"""Entry point of the packaged USB camera reader (SmartTrack.Vision.exe)."""

import sys

from smarttrack_vision.cli import main

if __name__ == "__main__":
    sys.exit(main())
