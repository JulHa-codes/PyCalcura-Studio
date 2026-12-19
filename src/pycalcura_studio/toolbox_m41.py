"""Frequently used commands introduced in M41."""

from .dialogs_m41 import dialogs_m41_functions
from .filter_design_m41 import filter_design_m41_functions
from .media_m41 import files_m41_functions, frame_m41_functions, media_m41_functions
from .numeric_m41 import (geometry_m41_functions, hanning, numeric_m41_functions, statistics_m41_functions)
from .spreadsheet_m41 import spreadsheet_m41_functions
from .statistical_trees_m41 import statistics_trees_m41_functions
from .text_m41 import text_m41_functions


def numeric_m41_groups():
    return {
        "Numerical methods": numeric_m41_functions() + geometry_m41_functions(),
        "Statistics": statistics_m41_functions() + statistics_trees_m41_functions(),
        "Signal processing": (hanning, *filter_design_m41_functions()),
        "Text": text_m41_functions(),
        "File I/O": spreadsheet_m41_functions() + files_m41_functions(),
        "Audio": media_m41_functions(),
        "Image processing": frame_m41_functions(),
        "Dialogs": dialogs_m41_functions(),
    }
