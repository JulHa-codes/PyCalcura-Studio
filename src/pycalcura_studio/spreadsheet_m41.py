"""Writing cells of .xlsx workbooks; an existing workbook keeps its other sheets and its formatting."""

import os
import re
import tempfile
import zipfile
from io import BytesIO
from xml.etree import ElementTree

import numpy as np

from .container_types_m26 import CellArray, _make_struct
from .statistical_learning import _outputs
from .text_chars_m26 import CharArray, char, char_text


_MAIN = "http://schemas.openxmlformats.org/spreadsheetml/2006/main"
_REL = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
_PKG = "http://schemas.openxmlformats.org/package/2006/relationships"
_TYPES = "http://schemas.openxmlformats.org/package/2006/content-types"
_SHEET_TYPE = "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"
_HEAD = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>\n'


def column_letters(number):
    """Column letters of a one-based column number."""
    letters = ""
    while number:
        number, rest = divmod(number - 1, 26)
        letters = chr(65 + rest) + letters
    return letters


def cell_position(reference):
    """Zero-based row and column of a reference such as B3; a missing part is None."""
    match = re.fullmatch(r"\$?([A-Za-z]{0,3})\$?(\d*)", reference.strip())
    if not match or not match[0]:
        raise ValueError(f"Invalid cell reference {reference!r}")
    column = None
    if match[1]:
        column = 0
        for letter in match[1].upper():
            column = column * 26 + ord(letter) - 64
        column -= 1
    return int(match[2]) - 1 if match[2] else None, column


def parse_range(text):
    """(first row, first column, last row, last column) of a range; None leaves a side open."""
    first, _, last = text.partition(":")
    start = cell_position(first)
    if not last:
        return (*start, None, None)
    stop = cell_position(last)
    return (*start, *stop)


def _scalar(value):
    """A cell value as None, bool, float or text."""
    if isinstance(value, CharArray):
        text = char_text(value)
        return text if isinstance(text, str) else "\n".join(text.ravel())
    if isinstance(value, np.ndarray):
        if value.size == 0:
            return None
        if value.size != 1:
            raise TypeError("Each spreadsheet cell takes one number or text")
        value = value.reshape(-1)[0]
    if value is None or isinstance(value, str):
        return value
    if isinstance(value, (bool, np.bool_)):
        return bool(value)
    if isinstance(value, np.datetime64):
        return None if np.isnat(value) else str(value.astype("datetime64[s]")).replace("T", " ")
    if isinstance(value, (int, float, np.number)) and not np.iscomplexobj(value):
        return float(value) if np.isfinite(value) else None
    return str(value)


def grid_of(data):
    """Rows of cell values from a matrix, a cell array or nested lists."""
    if isinstance(data, CharArray) or isinstance(data, str):
        return [[_scalar(data)]]
    array = np.asarray(data, dtype=object) if not isinstance(data, np.ndarray) else np.asarray(data)
    if array.ndim < 2:
        array = array.reshape(1, -1)
    if array.ndim > 2:
        raise ValueError("Spreadsheet data must have two dimensions")
    return [[_scalar(value) for value in row] for row in array]


def _cell(reference, value, style=None):
    cell = ElementTree.Element(f"{{{_MAIN}}}c", {"r": reference})
    if style is not None:
        cell.set("s", style)
    if isinstance(value, bool):
        cell.set("t", "b")
        ElementTree.SubElement(cell, f"{{{_MAIN}}}v").text = "1" if value else "0"
    elif isinstance(value, str):
        cell.set("t", "inlineStr")
        node = ElementTree.SubElement(ElementTree.SubElement(cell, f"{{{_MAIN}}}is"), f"{{{_MAIN}}}t")
        node.text = re.sub(r"[\x00-\x08\x0b\x0c\x0e-\x1f]", "", value)
        node.set("{http://www.w3.org/XML/1998/namespace}space", "preserve")
    elif value is not None:
        ElementTree.SubElement(cell, f"{{{_MAIN}}}v").text = repr(value)
    return cell


def _fill(root, grid, row0, column0, clear):
    """Place values in the sheet; cells keep their style."""
    data = root.find(f"{{{_MAIN}}}sheetData")
    if clear:
        for row in list(data):
            data.remove(row)
    rows = {int(row.get("r", k + 1)): row for k, row in enumerate(data)}
    for k, values in enumerate(grid):
        number = row0 + k + 1
        row = rows.get(number)
        if row is None:
            row = rows[number] = ElementTree.Element(f"{{{_MAIN}}}row", {"r": str(number)})
        row.attrib.pop("spans", None)
        cells = {}
        for position, cell in enumerate(row.findall(f"{{{_MAIN}}}c")):
            place = cell_position(cell.get("r"))[1] if cell.get("r") else position
            cells[place] = cell
            row.remove(cell)
        for j, value in enumerate(values):
            place = column0 + j
            old = cells.get(place)
            style = old.get("s") if old is not None else None
            if value is None and style is None:
                cells.pop(place, None)
            else:
                cells[place] = _cell(f"{column_letters(place + 1)}{number}", value, style)
        for place, cell in enumerate(cells[key] for key in sorted(cells)):
            row.insert(place, cell)
    for row in list(data):
        data.remove(row)
    for number in sorted(rows):
        if len(rows[number]) or len(rows[number].attrib) > 1:
            data.append(rows[number])
    dimension = root.find(f"{{{_MAIN}}}dimension")
    if dimension is not None:
        root.remove(dimension)


def _read_xml(raw):
    """Parse a part and keep its namespace prefixes for writing."""
    for _, (prefix, address) in ElementTree.iterparse(BytesIO(raw), events=("start-ns",)):
        if not re.fullmatch(r"ns\d+", prefix):
            ElementTree.register_namespace(prefix, address)
    root = ElementTree.fromstring(raw)
    for name in list(root.attrib):
        if name.endswith("}Ignorable"):
            del root.attrib[name]  # it names prefixes that may no longer be declared
    return root


def _write_xml(root):
    return (_HEAD + ElementTree.tostring(root, encoding="unicode")).encode("utf-8")


def _new_workbook():
    empty = f'{_HEAD}<worksheet xmlns="{_MAIN}"><sheetData/></worksheet>'
    return {
        "[Content_Types].xml": f'{_HEAD}<Types xmlns="{_TYPES}"><Default Extension="rels" ContentType="application/'
        'vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/>'
        '<Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.'
        f'spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="{_SHEET_TYPE}"/>'
        "</Types>",
        "_rels/.rels": f'{_HEAD}<Relationships xmlns="{_PKG}"><Relationship Id="rId1" Type="{_REL}/officeDocument" '
        'Target="xl/workbook.xml"/></Relationships>',
        "xl/workbook.xml": f'{_HEAD}<workbook xmlns="{_MAIN}" xmlns:r="{_REL}"><sheets><sheet name="Sheet1" '
        'sheetId="1" r:id="rId1"/></sheets></workbook>',
        "xl/_rels/workbook.xml.rels": f'{_HEAD}<Relationships xmlns="{_PKG}"><Relationship Id="rId1" Type="{_REL}/'
        'worksheet" Target="worksheets/sheet1.xml"/></Relationships>',
        "xl/worksheets/sheet1.xml": empty,
    }


def write_cells(path, grid, sheet=None, start=(0, 0), *, replace=False, append=False):
    """Write rows of values into a sheet, creating the workbook or the sheet when missing.

    ``sheet`` is a name or a one-based number. ``replace`` clears the sheet first and ``append`` writes
    below its last row.
    """
    path = os.path.abspath(os.path.expanduser(str(path)))
    if os.path.splitext(path)[1].casefold() not in (".xlsx", ".xlsm"):
        raise ValueError("Spreadsheets are written as .xlsx files")
    ElementTree.register_namespace("", _MAIN)
    ElementTree.register_namespace("r", _REL)
    fresh = not os.path.exists(path)
    if fresh and sheet is not None and not isinstance(sheet, str) and np.size(sheet) == 1 and np.ravel(sheet)[0] > 1:
        write_cells(path, [], int(np.ravel(sheet)[0]) - 1)  # the sheets before it stay empty
        fresh = False
    if fresh:
        parts = {name: text.encode("utf-8") for name, text in _new_workbook().items()}
    else:
        with zipfile.ZipFile(path) as archive:
            parts = {item.filename: archive.read(item) for item in archive.infolist() if not item.is_dir()}
    book = _read_xml(parts["xl/workbook.xml"])
    relations = ElementTree.fromstring(parts["xl/_rels/workbook.xml.rels"])
    sheets = book.find(f"{{{_MAIN}}}sheets")
    entries = list(sheets)
    names = [entry.get("name") for entry in entries]
    if sheet is None:
        sheet = 1
    if not isinstance(sheet, str):
        number = int(np.asarray(sheet).reshape(-1)[0])
        if number < 1:
            raise ValueError("Sheet numbers start at 1")
        while len(names) < number - 1:
            names.append(f"Sheet{len(names) + 1}")
        sheet = names[number - 1] if number <= len(entries) else f"Sheet{number}"
        names = names[:len(entries)]
    if len(sheet) > 31 or re.search(r"[\[\]:*?/\\]", sheet) or not sheet:
        raise ValueError(f"Invalid sheet name {sheet!r}")
    position = next((k for k, name in enumerate(names) if name.casefold() == sheet.casefold()), None)
    if position is None and fresh:
        entries[0].set("name", sheet)
        position = 0
    if position is None:
        numbers = [int(m[1]) for name in parts if (m := re.fullmatch(r"xl/worksheets/sheet(\d+)\.xml", name))]
        file = f"sheet{max(numbers, default=0) + 1}.xml"
        identifiers = {item.get("Id") for item in relations}
        key = next(f"rId{k}" for k in range(1, 10000) if f"rId{k}" not in identifiers)
        ElementTree.SubElement(relations, f"{{{_PKG}}}Relationship", {
            "Id": key, "Type": f"{_REL}/worksheet", "Target": f"worksheets/{file}"})
        used = [int(entry.get("sheetId", "0")) for entry in entries]
        ElementTree.SubElement(sheets, f"{{{_MAIN}}}sheet", {
            "name": sheet, "sheetId": str(max(used, default=0) + 1), f"{{{_REL}}}id": key})
        types = ElementTree.fromstring(parts["[Content_Types].xml"])
        ElementTree.SubElement(types, f"{{{_TYPES}}}Override", {
            "PartName": f"/xl/worksheets/{file}", "ContentType": _SHEET_TYPE})
        parts["[Content_Types].xml"] = _write_types(types)
        part = f"xl/worksheets/{file}"
        parts[part] = f'{_HEAD}<worksheet xmlns="{_MAIN}"><sheetData/></worksheet>'.encode()
    else:
        key = list(sheets)[position].get(f"{{{_REL}}}id")
        target = next(item.get("Target") for item in relations if item.get("Id") == key).lstrip("/")
        part = target if target.startswith("xl/") else "xl/" + target
    if "xl/calcChain.xml" in parts:  # it may list formulas that were replaced; readers build it again
        del parts["xl/calcChain.xml"]
        for item in list(relations):
            if item.get("Target", "").endswith("calcChain.xml"):
                relations.remove(item)
        types = ElementTree.fromstring(parts["[Content_Types].xml"])
        for item in list(types):
            if item.get("PartName") == "/xl/calcChain.xml":
                types.remove(item)
        parts["[Content_Types].xml"] = _write_types(types)
    parts["xl/workbook.xml"] = _write_xml(book)
    root = _read_xml(parts[part])
    row0, column0 = start
    if append:
        data = root.find(f"{{{_MAIN}}}sheetData")
        row0 = max((int(row.get("r", k + 1)) for k, row in enumerate(data)), default=0)
    _fill(root, grid, row0 or 0, column0 or 0, replace)
    parts[part] = _write_xml(root)
    ElementTree.register_namespace("", _PKG)
    parts["xl/_rels/workbook.xml.rels"] = _write_xml(relations)
    ElementTree.register_namespace("", _MAIN)
    descriptor, temporary = tempfile.mkstemp(prefix=".pycalcura-studio-", dir=os.path.dirname(path))
    try:
        with os.fdopen(descriptor, "wb") as stream, zipfile.ZipFile(stream, "w", zipfile.ZIP_DEFLATED) as archive:
            for name in sorted(parts, key=lambda n: n != "[Content_Types].xml"):
                archive.writestr(name, parts[name])
        os.replace(temporary, path)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def _write_types(types):
    ElementTree.register_namespace("", _TYPES)
    try:
        return _write_xml(types)
    finally:
        ElementTree.register_namespace("", _MAIN)


def is_spreadsheet(filename):
    return os.path.splitext(str(filename))[1].casefold() in (".xlsx", ".xlsm")


def _name(value):
    text = value if isinstance(value, str) else char_text(value)
    return text if isinstance(text, str) else None


# ---------------------------------------------------------------- commands

def xlsread(filename, sheet=None, xlrange=None, *, nargout=1):
    """Read a worksheet: the numbers, the texts and all cells as one, two or three outputs.

    The numbers cover the smallest block that contains numeric cells, with NaN for other cells. sheet is a
    name or number and xlrange a block such as 'A2:C10'. Text files with a spreadsheet layout work as well.

    Example: f = tempname() + '.xlsx'; xlswrite(f, [[1, 2], [3, 4]]); xlsread(f)
    """
    from .data_import import _raw_grid, detect

    path = os.path.expanduser(_name(filename) or "")
    if not os.path.splitext(path)[1]:
        path += ".xlsx"
    sheet = _name(sheet) if _name(sheet) is not None else sheet
    if isinstance(sheet, str) and xlrange is None and re.fullmatch(r"[A-Za-z]{1,3}\d*:[A-Za-z]{1,3}\d*", sheet):
        sheet, xlrange = None, sheet
    if sheet is not None and not isinstance(sheet, str):
        sheet = int(np.asarray(sheet).reshape(-1)[0]) if np.size(sheet) else None
    if is_spreadsheet(path):
        from .data_import import _Workbook

        grid = _Workbook(path).rows(sheet)[0]
    else:
        grid = _raw_grid(path, dict(detect(path)))
    if xlrange is not None and _name(xlrange):
        row0, column0, row1, column1 = parse_range(_name(xlrange))
        grid = [row[column0 or 0:None if column1 is None else column1 + 1]
                for row in grid[row0 or 0:None if row1 is None else row1 + 1]]
    width = max((len(row) for row in grid), default=0)
    grid = [list(row) + [None] * (width - len(row)) for row in grid]
    numbers, texts, raw = [], [], []
    for row in grid:
        for value in row:
            number = float(value) if isinstance(value, (bool, int, float)) else np.nan
            if isinstance(value, str) and not is_spreadsheet(path):
                try:
                    number = float(value)
                except ValueError:
                    pass
            text = "" if value is None or not np.isnan(number) else str(value)
            numbers.append(number)
            texts.append(char(text))
            raw.append(np.nan if value is None or value == "" else number if not np.isnan(number) else char(str(value)))
    shape = len(grid), width
    matrix = np.array(numbers).reshape(shape) if numbers else np.zeros((0, 0))
    present = ~np.isnan(matrix)
    if present.any():
        rows, columns = np.flatnonzero(present.any(axis=1)), np.flatnonzero(present.any(axis=0))
        matrix = matrix[rows[0]:rows[-1] + 1, columns[0]:columns[-1] + 1]
    else:
        matrix = np.zeros((0, 0))

    def cells(values):
        array = np.empty(len(values), dtype=object)
        array[:] = values
        return CellArray(shape, array.reshape(shape).ravel(order="F"))

    return _outputs(nargout, matrix, cells(texts), cells(raw))


def xlswrite(filename, A, sheet=None, xlrange=None, *, nargout=1):
    """Write a matrix or cell array to a worksheet and return whether it worked.

    The file is created when missing. Other sheets and cells of an existing workbook stay unchanged.
    sheet is a name or number and xlrange the first cell or the block to fill.

    Example: f = tempname() + '.xlsx'; xlswrite(f, [[1, 2], [3, 4]], 'Data', 'B2')
    """
    path = _name(filename)
    if not path:
        raise TypeError("File name must be text")
    if not os.path.splitext(path)[1]:
        path += ".xlsx"
    sheet = _name(sheet) if _name(sheet) is not None else sheet
    if isinstance(sheet, str) and xlrange is None and re.fullmatch(r"[A-Za-z]{1,3}\d+(:[A-Za-z]{1,3}\d+)?", sheet):
        sheet, xlrange = None, sheet
    grid = grid_of(A)
    row0, column0, row1, column1 = parse_range(_name(xlrange)) if xlrange is not None and _name(xlrange) \
        else (0, 0, None, None)
    if row1 is not None:
        grid = grid[:row1 - (row0 or 0) + 1]
    if column1 is not None:
        grid = [row[:column1 - (column0 or 0) + 1] for row in grid]
    if sheet is not None and not isinstance(sheet, str) and np.size(sheet) == 0:
        sheet = None
    write_cells(path, grid, sheet, (row0 or 0, column0 or 0))
    return _outputs(nargout, True, _make_struct((1, 1), ("message", "identifier"), [(char(""), char(""))]))


def spreadsheet_m41_functions():
    return (xlsread, xlswrite)
