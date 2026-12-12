"""Load providers/slipmat as music_assistant.providers.slipmat, as the MA community catalog does."""

from __future__ import annotations

import pathlib

import music_assistant.providers as ma_providers

PROVIDERS_DIR = pathlib.Path(__file__).resolve().parent.parent / "providers"
if str(PROVIDERS_DIR) not in ma_providers.__path__:
    ma_providers.__path__.append(str(PROVIDERS_DIR))
