"""Small OpenDocument helpers, standard library only: write the sample files, read tables, change a cell, build the report."""
import copy
import os
import re
import zipfile
import xml.etree.ElementTree as ET
from xml.sax.saxutils import escape, quoteattr

NS = {"table": "urn:oasis:names:tc:opendocument:xmlns:table:1.0", "text": "urn:oasis:names:tc:opendocument:xmlns:text:1.0",
      "office": "urn:oasis:names:tc:opendocument:xmlns:office:1.0"}
T = "{%s}" % NS["table"]
HEAD = ('<?xml version="1.0" encoding="UTF-8"?>\n<office:document office:version="1.3" office:mimetype="application/vnd.oasis.opendocument.{kind}" '
        + " ".join(f'xmlns:{k}="urn:oasis:names:tc:opendocument:xmlns:{k}:1.0"' for k in ("office", "table", "text", "style", "presentation"))
        + ' xmlns:draw="urn:oasis:names:tc:opendocument:xmlns:drawing:1.0"'
        + ' xmlns:fo="urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0" xmlns:svg="urn:oasis:names:tc:opendocument:xmlns:svg-compatible:1.0" xmlns:xlink="http://www.w3.org/1999/xlink">')
TAIL = "</office:document>\n"


def p(t, style=None):
    return f"<text:p{' text:style-name=' + quoteattr(style) if style else ''}>{escape(str(t))}</text:p>"


def h(t, level=1):
    return f'<text:h text:outline-level="{level}">{escape(str(t))}</text:h>'


def number(v):
    """12, -3.5 and 1,200 are numbers. 1,5 and 007 stay text: guessing would change what was typed."""
    v = str(v).strip()
    ok = re.fullmatch(r"[+-]?(0|[1-9]\d*|[1-9]\d{0,2}(,\d{3})+)(\.\d+)?", v)
    return (float(v.replace(",", "")), True) if ok else (0, False)


def table(name, rows):
    cols = max((len(r) for r in rows), default=1)
    out = [f'<table:table table:name={quoteattr(name)}><table:table-column table:number-columns-repeated="{cols}" table:style-name="co"/>']
    for r in rows:
        out.append("<table:table-row>")
        for c in r:
            n, ok = number(c)
            attr = f' office:value-type="float" office:value="{n}"' if ok else ' office:value-type="string"'
            out.append(f'<table:table-cell table:style-name="ce"{attr}>{p(c)}</table:table-cell>')
        out.append("</table:table-row>")
    return "".join(out) + "</table:table>"


CELLS = ('<office:automatic-styles><style:style style:name="co" style:family="table-column"><style:table-column-properties style:column-width="4cm"/></style:style>'
         '<style:style style:name="ce" style:family="table-cell"><style:table-cell-properties fo:border="0.5pt solid #999999" fo:padding="0.12cm"/></style:style></office:automatic-styles>')


def spreadsheet(sheets):
    return (HEAD.format(kind="spreadsheet") + CELLS + "<office:body><office:spreadsheet>"
            + "".join(table(n, rows) for n, rows in sheets) + "</office:spreadsheet></office:body>" + TAIL)


def chart(rows, title):
    """A bar chart of the first number column, drawn with document shapes so it needs no chart object."""
    data = [(r[0], next((number(c)[0] for c in r[1:] if number(c)[1]), 0)) for r in rows[1:13]]
    top = max((abs(v) for _, v in data), default=1) or 1
    out = [p(""), p(f"Chart: {title}, {rows[0][1] if len(rows[0]) > 1 else ''}")]
    for label, v in data:
        w = max(.1, 9 * abs(v) / top)
        out.append(f'<text:p><draw:rect text:anchor-type="as-char" draw:style-name="bar" svg:width="{w:.2f}cm" svg:height="0.45cm"/>'
                   f' {escape(str(label))}  {v:g}</text:p>')
    return "".join(out)


BAR = ('<office:automatic-styles><style:style style:name="bar" style:family="graphic"><style:graphic-properties draw:fill="solid" draw:fill-color="#1f3a5f" draw:stroke="none"/></style:style>'
       + CELLS.split("<office:automatic-styles>")[1])


def document(parts):
    """parts: [("h", text) | ("p", text) | ("table", name, rows)]"""
    body = []
    for part in parts:
        if part[0] == "h":
            body.append(h(part[1]))
        elif part[0] == "p":
            body.append(p(part[1]))
        else:
            body.append(h(part[1], 2) + table(part[1], part[2]) + chart(part[2], part[1]))
    return HEAD.format(kind="text") + BAR + "<office:body><office:text>" + "".join(body) + "</office:text></office:body>" + TAIL


def slides(pages):
    out = []
    for i, (title, lines) in enumerate(pages):
        out.append(f'<draw:page draw:name="s{i + 1}" draw:master-page-name="Default">'
                   f'<draw:frame draw:style-name="plain" svg:x="2cm" svg:y="1.5cm" svg:width="24cm" svg:height="3cm"><draw:text-box>{p(title, "title")}</draw:text-box></draw:frame>'
                   f'<draw:frame draw:style-name="plain" svg:x="2cm" svg:y="5.5cm" svg:width="24cm" svg:height="8cm"><draw:text-box>{"".join(p(x) for x in lines)}</draw:text-box></draw:frame></draw:page>')
    styles = ('<office:automatic-styles><style:page-layout style:name="pl"><style:page-layout-properties fo:page-width="28cm" fo:page-height="15.75cm"/></style:page-layout>'
              '<style:style style:name="plain" style:family="graphic"><style:graphic-properties draw:fill="none" draw:stroke="none"/></style:style>'
              '<style:style style:name="title" style:family="paragraph"><style:text-properties fo:font-size="36pt" fo:font-weight="bold"/></style:style></office:automatic-styles>'
              '<office:master-styles><style:master-page style:name="Default" style:page-layout-name="pl"/></office:master-styles>')
    return HEAD.format(kind="presentation") + styles + "<office:body><office:presentation>" + "".join(out) + "</office:presentation></office:body>" + TAIL


def tables(path):
    """Sheets of a .ods or flat .fods file: [(name, rows of strings)], at most 200 rows and 30 columns."""
    if str(path).lower().endswith(".ods"):
        with zipfile.ZipFile(path) as z:
            root = ET.fromstring(z.read("content.xml"))
    else:
        root = ET.parse(path).getroot()
    out = []
    for t in root.iter(T + "table"):
        rows = []
        for row in t.iter(T + "table-row"):
            cells = []
            for c in row:
                if c.tag not in (T + "table-cell", T + "covered-table-cell"):
                    continue
                value = "\n".join("".join(x.itertext()) for x in c.findall("text:p", NS))
                cells += [value] * min(int(c.get(T + "number-columns-repeated", "1")), 30 - len(cells))
            while cells and not cells[-1]:
                cells.pop()
            rows += [cells] * min(int(row.get(T + "number-rows-repeated", "1")), 200 - len(rows))
        while rows and not rows[-1]:
            rows.pop()
        width = max((len(r) for r in rows), default=0)
        out.append((t.get(T + "name"), [r + [""] * (width - len(r)) for r in rows]))
    return out


def formulas(path):
    return any(c.get(T + "formula") for c in ET.parse(path).getroot().iter(T + "table-cell"))


def pick(parents, items, repeat, index):
    """The element at an index, where one element may stand for many. Such a run is split, so only one of them changes."""
    for el in items:
        n = int(el.get(repeat, "1"))
        if index >= n:
            index -= n
            continue
        parent, at = parents[el], list(parents[el]).index(el)
        for count, where in ((n - index - 1, at + 1), (index, at)):
            if count:
                twin = copy.deepcopy(el)
                twin.set(repeat, str(count))
                parent.insert(where, twin)
        el.attrib.pop(repeat, None)
        return el
    return None


def set_cell(path, sheet, row, col, value):
    """Change one cell of a flat spreadsheet in place; styles, other sheets and everything else stay as they are."""
    names = [pair for _, pair in ET.iterparse(path, events=["start-ns"])]
    for prefix, uri in names:
        try:
            ET.register_namespace(prefix, uri)
        except ValueError:
            pass
    root = ET.parse(path).getroot()
    parents = {c: parent for parent in root.iter() for c in parent}
    t = next(t for t in root.iter(T + "table") if t.get(T + "name") == sheet)
    r = pick(parents, list(t.iter(T + "table-row")), T + "number-rows-repeated", row)
    if r is None:
        raise ValueError("that row does not exist")
    cells = [c for c in r if c.tag in (T + "table-cell", T + "covered-table-cell")]
    cell = pick(parents, cells, T + "number-columns-repeated", col)
    if cell is None:                                         # the row ends before this column
        gap = col - sum(int(c.get(T + "number-columns-repeated", "1")) for c in cells)
        if gap:
            ET.SubElement(r, T + "table-cell", {T + "number-columns-repeated": str(gap)})
        cell = ET.SubElement(r, T + "table-cell")
    for k in [k for k in cell.attrib if k.split("}")[-1] in ("value-type", "value", "date-value", "time-value", "boolean-value", "string-value", "currency")]:
        del cell.attrib[k]
    for old in cell.findall("text:p", NS):
        cell.remove(old)
    if value:
        n, ok = number(value)
        cell.set("{%s}value-type" % NS["office"], "float" if ok else "string")
        if ok:
            cell.set("{%s}value" % NS["office"], f"{n:.15g}")
        for i, line in enumerate(value.split("\n")):
            para = ET.Element("{%s}p" % NS["text"])
            para.text = line
            cell.insert(i, para)
    text = ET.tostring(root, encoding="unicode")
    end = text.index(">")
    # A prefix can be used only inside attribute values, where the writer does not see it.
    lost = "".join(f' xmlns:{k}="{uri}"' for k, uri in dict(names).items() if k and f"xmlns:{k}=" not in text[:end])
    tmp = path.with_name(path.name + ".mux-tmp")
    try:
        tmp.write_text('<?xml version="1.0" encoding="UTF-8"?>\n' + text[:end] + lost + text[end:], encoding="utf-8", newline="\n")
        os.replace(tmp, path)
    finally:
        tmp.unlink(missing_ok=True)
