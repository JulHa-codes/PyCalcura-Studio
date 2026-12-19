"""Core commands introduced in M40: file channels, system access, JSON and further numerics."""

from .file_channels_m40 import file_channels_m40_functions
from .json_m40 import json_m40_functions
from .numeric_m40 import numeric_m40_functions
from .system_m40 import system_m40_functions


def numeric_m40_groups():
    return {
        "File I/O": file_channels_m40_functions(),
        "Files and system": system_m40_functions(),
        "Data formats": json_m40_functions(),
        "Numerical methods": numeric_m40_functions(),
    }
