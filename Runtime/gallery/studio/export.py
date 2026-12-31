"""PNG and PDF through the browser already on the PC (same renderer as the screen); PPTX written by hand with zipfile."""
import base64
import json
import re
import shutil
import subprocess
import tempfile
import zipfile
from pathlib import Path
from xml.sax.saxutils import escape

import muxapp
from deck import DATA, ROOT

ASSETS = DATA / "assets"
OUT = DATA / "exports"
MIME = {"png": "image/png", "jpg": "image/jpeg", "gif": "image/gif", "webp": "image/webp"}


def themes():
    s = (ROOT / "web" / "themes.js").read_text("utf-8")
    return json.loads(s[s.index("{"):s.rindex("}") + 1])


def browser():
    path, why = muxapp.find("STUDIO_BROWSER", ("google-chrome", "chromium", "chromium-browser", "msedge", "microsoft-edge"), ("chrome.exe", "msedge.exe"),
                            globs=(("/Applications", "Google Chrome.app/Contents/MacOS/Google Chrome"), ("/Applications", "Microsoft Edge.app/Contents/MacOS/Microsoft Edge")))
    if not path:
        raise RuntimeError(f"PNG and PDF need Edge, Chrome or Chromium on this computer ({why}).")
    return path


def page_html(doc, pages, fonts=True):
    """A self-contained HTML file that draws the pages with web/render.js."""
    js = "const THEMES=" + json.dumps(themes()) + ";\n"
    js += re.sub(r"^import .*$", "", (ROOT / "web" / "render.js").read_text("utf-8"), flags=re.M)
    js = re.sub(r"^export ", "", js, flags=re.M)
    urls = {}
    for p in pages:
        for e in p["els"]:
            name = e.get("preview") or e.get("src")
            f = ASSETS / str(name)
            if e["type"] == "image" and name and f.is_file():
                urls[e.get("src")] = f.as_uri()
    css = ""
    for fam, file, style in (("Newsreader", "newsreader-latin", "normal"), ("Newsreader", "newsreader-italic-latin", "italic"),
                             ("IBM Plex Sans", "ibm-plex-sans-latin", "normal"), ("JetBrains Mono", "jetbrains-mono-latin", "normal")):
        data = base64.b64encode((ROOT / "web" / "fonts" / f"{file}.woff2").read_bytes()).decode()
        css += f"@font-face{{font-family:'{fam}';src:url(data:font/woff2;base64,{data});font-weight:100 800;font-style:{style}}}"
    data = json.dumps({"doc": {"theme": doc["theme"]}, "pages": pages, "urls": urls}).replace("<", "\\u003c")
    return f"""<!doctype html><meta charset="utf-8"><style>{css}
@page{{size:1280px 720px;margin:0}}html,body{{margin:0;padding:0;-webkit-print-color-adjust:exact;print-color-adjust:exact}}
svg{{display:block;width:1280px;height:720px;break-after:page;break-inside:avoid;overflow:hidden}}</style><body><script>
{js}
const D={data};
Promise.all(['40px Newsreader','italic 40px Newsreader','700 40px Newsreader','40px "IBM Plex Sans"','700 40px "IBM Plex Sans"','40px "JetBrains Mono"'].map(f=>document.fonts.load(f)))
.then(()=>{{document.body.innerHTML=D.pages.map(p=>pageSVG(D.doc,p,D.urls)).join('')}});
</script>"""


def run_browser(html, args, out):
    exe = browser()
    with tempfile.TemporaryDirectory(prefix="studio-", ignore_cleanup_errors=True) as tmp:
        src, dst = Path(tmp) / "page.html", Path(tmp) / out
        src.write_text(html, encoding="utf-8")
        cmd = [exe, "--headless=new", "--disable-gpu", "--no-first-run", "--hide-scrollbars", "--disable-extensions", "--allow-file-access-from-files",
               f"--user-data-dir={Path(tmp) / 'profile'}", "--virtual-time-budget=6000", "--run-all-compositor-stages-before-draw"]
        cmd += [a.replace("OUT", str(dst)) for a in args] + [src.as_uri()]
        p = muxapp.popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        muxapp.on_cancel(lambda: muxapp.end_tree(p.pid))
        try:
            p.wait(timeout=90)
        except subprocess.TimeoutExpired:
            muxapp.end_tree(p.pid)
            raise RuntimeError("the browser took longer than 90 seconds and was stopped") from None
        if muxapp.cancelled():
            raise RuntimeError("Stopped.")
        if not dst.is_file():
            raise RuntimeError("the browser did not produce a file")
        OUT.mkdir(parents=True, exist_ok=True)
        final = OUT / out
        shutil.move(str(dst), final)
        return final


def png(doc, index):
    return run_browser(page_html(doc, [doc["pages"][index]]), ["--window-size=1280,720", "--force-device-scale-factor=1", "--screenshot=OUT"], f"page-{index + 1}.png")


def pdf(doc):
    return run_browser(page_html(doc, doc["pages"]), ["--no-pdf-header-footer", "--print-to-pdf=OUT"], "deck.pdf")


# -- pptx ----------------------------------------------------------------------------------------
EMU = 9525                                                      # 1280x720 units = a 16:9 slide of 13.33 x 7.5 in
NS = ('xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" '
      'xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" '
      'xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main"')
REL = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/"
CT = "application/vnd.openxmlformats-officedocument."
FONTS = {"serif": "Georgia", "sans": "Segoe UI", "mono": "Consolas"}
TREE = '<p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/>'


def rels(items):
    body = "".join(f'<Relationship Id="rId{i + 1}" Type="{REL}{t}" Target="{target}"/>' for i, (t, target) in enumerate(items))
    return f'<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">{body}</Relationships>'


def color(t, c, default=None):
    if c == "none":
        return None
    v = t.get(c) if c in t else c if isinstance(c, str) and re.fullmatch(r"#[0-9a-fA-F]{6}", c) else t.get(default) if default else None
    return v.lstrip("#").upper() if v else None


def fill(c):
    return f'<a:solidFill><a:srgbClr val="{c}"/></a:solidFill>' if c else "<a:noFill/>"


def xfrm(e, tag="a:xfrm"):
    rot = f' rot="{int((e.get("rot", 0) % 360) * 60000)}"' if e.get("rot") else ""
    return f'<{tag}{rot}><a:off x="{int(e["x"] * EMU)}" y="{int(e["y"] * EMU)}"/><a:ext cx="{max(1, int(e["w"] * EMU))}" cy="{max(1, int(e["h"] * EMU))}"/></{tag}>'


def shape(t, e, sid, geom, fill_xml, line_xml="<a:ln><a:noFill/></a:ln>", tx=""):
    return (f'<p:sp><p:nvSpPr><p:cNvPr id="{sid}" name="{e["type"]} {sid}"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>'
            f'<p:spPr>{xfrm(e)}<a:prstGeom prst="{geom}"><a:avLst/></a:prstGeom>{fill_xml}{line_xml}</p:spPr>{tx}</p:sp>')


def text_body(t, e):
    size = e.get("size", 28)
    face = FONTS[t["body"] if e.get("font") == "body" or not e.get("font") else "mono" if e["font"] == "mono" else t["head"]]
    c = color(t, e.get("color"), "ink")
    paras = []
    for line in str(e.get("text", "")).split("\n"):
        ppr = f'algn="{ {"center": "ctr", "right": "r"}.get(e.get("align"), "l") }"'
        bullet = "<a:buNone/>"
        if e.get("bullets") and line:
            ind = int(size * 1.1 * EMU)
            ppr += f' marL="{ind}" indent="-{ind}"'
            bullet = f'<a:buClr><a:srgbClr val="{color(t, "accent")}"/></a:buClr><a:buSzPct val="70000"/><a:buFont typeface="Arial"/><a:buChar char="&#9632;"/>'
        props = f'lang="en-US" sz="{int(size * 75)}" b="{int(bool(e.get("bold")))}" i="{int(bool(e.get("italic")))}" dirty="0"'
        font = f'{fill(c)}<a:latin typeface="{face}"/>'
        run = f"<a:r><a:rPr {props}>{font}</a:rPr><a:t>{escape(line)}</a:t></a:r>" if line else ""
        spacing = 93000 if size > 40 else 112000
        paras.append(f'<a:p><a:pPr {ppr}><a:lnSpc><a:spcPct val="{spacing}"/></a:lnSpc>{bullet}</a:pPr>{run}<a:endParaRPr {props}>{font}</a:endParaRPr></a:p>')
    anchor = {"middle": "ctr", "bottom": "b"}.get(e.get("valign"), "t")
    return f'<p:txBody><a:bodyPr wrap="square" lIns="0" tIns="0" rIns="0" bIns="0" anchor="{anchor}"><a:noAutofit/></a:bodyPr><a:lstStyle/>{"".join(paras)}</p:txBody>'


def slide_xml(doc, t, page, media):
    out, images, sid = [], [], 2
    deco = {"rule": (80, 56, 64, 4), "band": (0, 0, 12, 720), "block": (1224, 664, 56, 56)}.get(t.get("deco"))
    if deco:
        e = {"type": "rect", "x": deco[0], "y": deco[1], "w": deco[2], "h": deco[3]}
        out.append(shape(t, e, sid, "rect", fill(color(t, "accent"))))
        sid += 1
    for e in page["els"]:
        sw = e.get("strokeW", 0)
        ln = f'<a:ln w="{int(sw * EMU)}">{fill(color(t, e.get("stroke"), "accent"))}</a:ln>' if sw else "<a:ln><a:noFill/></a:ln>"
        if e["type"] in ("rect", "ellipse"):
            geom = "ellipse" if e["type"] == "ellipse" else "roundRect" if e.get("radius") else "rect"
            out.append(shape(t, e, sid, geom, fill(color(t, e.get("fill"), "surface")), ln))
        elif e["type"] == "text":
            out.append(shape(t, e, sid, "rect", "<a:noFill/>", tx=text_body(t, e)))
        elif e["type"] == "line":
            flat = {**e, "y": e["y"] + e["h"] / 2, "h": 0}
            end = '<a:tailEnd type="triangle"/>' if e.get("arrow") else ""
            out.append(f'<p:cxnSp><p:nvCxnSpPr><p:cNvPr id="{sid}" name="line {sid}"/><p:cNvCxnSpPr/><p:nvPr/></p:nvCxnSpPr><p:spPr>{xfrm(flat)}'
                       f'<a:prstGeom prst="line"><a:avLst/></a:prstGeom><a:ln w="{int((sw or 3) * EMU)}">{fill(color(t, e.get("color"), "ink"))}{end}</a:ln></p:spPr></p:cxnSp>')
        elif e["type"] == "image":
            src, pre = e.get("src"), e.get("preview")
            name = src if src and src.rsplit(".", 1)[-1] != "webp" else pre
            if not name or not (ASSETS / name).is_file():
                continue
            media.add(name)
            images.append(("image", f"../media/{name}"))
            crop = ""
            if e.get("iw") and e.get("ih") and e.get("fit") != "contain":
                box, pic = e["w"] / e["h"], e["iw"] / e["ih"]
                cut = int((1 - (box / pic if pic > box else pic / box)) / 2 * 100000)
                crop = f'<a:srcRect l="{cut}" r="{cut}"/>' if pic > box else f'<a:srcRect t="{cut}" b="{cut}"/>'
            out.append(f'<p:pic><p:nvPicPr><p:cNvPr id="{sid}" name="image {sid}"/><p:cNvPicPr/><p:nvPr/></p:nvPicPr><p:blipFill><a:blip r:embed="rId{len(images) + 1}"/>{crop}'
                       f'<a:stretch><a:fillRect/></a:stretch></p:blipFill><p:spPr>{xfrm(e)}<a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr></p:pic>')
        sid += 1
    bg = f'<p:bg><p:bgPr>{fill(color(t, page.get("bg"), "bg"))}<a:effectLst/></p:bgPr></p:bg>'
    return f'<?xml version="1.0" encoding="UTF-8"?><p:sld {NS}><p:cSld>{bg}<p:spTree>{TREE}{"".join(out)}</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sld>', images


def theme_xml():
    c = lambda n, v: f'<a:{n}><a:srgbClr val="{v}"/></a:{n}>'
    names = ["dk1", "lt1", "dk2", "lt2", "accent1", "accent2", "accent3", "accent4", "accent5", "accent6", "hlink", "folHlink"]
    vals = ["000000", "FFFFFF", "1C2333", "F6F2E8", "1F3A5F", "B0682A", "2F7A4B", "86570D", "B23A32", "2A4F86", "1F3A5F", "5F6570"]
    font = '<a:latin typeface="Segoe UI"/><a:ea typeface=""/><a:cs typeface=""/>'
    f3 = '<a:solidFill><a:schemeClr val="phClr"/></a:solidFill>' * 3
    lines = '<a:ln><a:solidFill><a:schemeClr val="phClr"/></a:solidFill></a:ln>' * 3
    return (f'<?xml version="1.0" encoding="UTF-8"?><a:theme xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" name="Studio"><a:themeElements>'
            f'<a:clrScheme name="Studio">{"".join(c(n, v) for n, v in zip(names, vals))}</a:clrScheme>'
            f'<a:fontScheme name="Studio"><a:majorFont>{font}</a:majorFont><a:minorFont>{font}</a:minorFont></a:fontScheme>'
            f'<a:fmtScheme name="Studio"><a:fillStyleLst>{f3}</a:fillStyleLst><a:lnStyleLst>{lines}</a:lnStyleLst>'
            f'<a:effectStyleLst>{"<a:effectStyle><a:effectLst/></a:effectStyle>" * 3}</a:effectStyleLst><a:bgFillStyleLst>{f3}</a:bgFillStyleLst></a:fmtScheme></a:themeElements></a:theme>')


CLRMAP = ('<p:clrMap bg1="lt1" tx1="dk1" bg2="lt2" tx2="dk2" accent1="accent1" accent2="accent2" accent3="accent3" accent4="accent4" '
          'accent5="accent5" accent6="accent6" hlink="hlink" folHlink="folHlink"/>')


def pptx(doc):
    t = themes().get(doc["theme"]) or themes()["ledger"]
    OUT.mkdir(parents=True, exist_ok=True)
    final = OUT / "deck.pptx"
    media, overrides = set(), []
    head = '<?xml version="1.0" encoding="UTF-8"?>'
    with zipfile.ZipFile(final, "w", zipfile.ZIP_DEFLATED) as z:
        def part(name, body, kind=None):
            z.writestr(name, body)
            if kind:
                overrides.append(f'<Override PartName="/{name}" ContentType="{CT}{kind}+xml"/>')
        pres_rels = [("slideMaster", "slideMasters/slideMaster1.xml"), ("notesMaster", "notesMasters/notesMaster1.xml"), ("theme", "theme/theme1.xml")]
        ids = []
        for i, page in enumerate(doc["pages"], 1):
            xml, images = slide_xml(doc, t, page, media)
            part(f"ppt/slides/slide{i}.xml", xml, "presentationml.slide")
            extra = [("slideLayout", "../slideLayouts/slideLayout1.xml")] + images
            if page.get("notes"):
                extra.append(("notesSlide", f"../notesSlides/notesSlide{i}.xml"))
                paras = "".join(f'<a:p><a:r><a:rPr lang="en-US"/><a:t>{escape(n)}</a:t></a:r></a:p>' for n in page["notes"].split("\n"))
                part(f"ppt/notesSlides/notesSlide{i}.xml", f'{head}<p:notes {NS}><p:cSld><p:spTree>{TREE}<p:sp><p:nvSpPr><p:cNvPr id="2" name="Notes"/><p:cNvSpPr/><p:nvPr><p:ph type="body" idx="1"/></p:nvPr></p:nvSpPr>'
                     f'<p:spPr/><p:txBody><a:bodyPr/><a:lstStyle/>{paras}</p:txBody></p:sp></p:spTree></p:cSld></p:notes>', "presentationml.notesSlide")
                z.writestr(f"ppt/notesSlides/_rels/notesSlide{i}.xml.rels", rels([("notesMaster", "../notesMasters/notesMaster1.xml"), ("slide", f"../slides/slide{i}.xml")]))
            z.writestr(f"ppt/slides/_rels/slide{i}.xml.rels", rels(extra))
            pres_rels.append(("slide", f"slides/slide{i}.xml"))
            ids.append(f'<p:sldId id="{255 + i}" r:id="rId{len(pres_rels)}"/>')
        part("ppt/presentation.xml", f'{head}<p:presentation {NS}><p:sldMasterIdLst><p:sldMasterId id="2147483648" r:id="rId1"/></p:sldMasterIdLst>'
             f'<p:notesMasterIdLst><p:notesMasterId r:id="rId2"/></p:notesMasterIdLst><p:sldIdLst>{"".join(ids)}</p:sldIdLst>'
             '<p:sldSz cx="12192000" cy="6858000"/><p:notesSz cx="6858000" cy="9144000"/></p:presentation>', "presentationml.presentation.main")
        z.writestr("ppt/_rels/presentation.xml.rels", rels(pres_rels))
        part("ppt/theme/theme1.xml", theme_xml(), "theme")
        part("ppt/theme/theme2.xml", theme_xml(), "theme")
        part("ppt/slideMasters/slideMaster1.xml", f'{head}<p:sldMaster {NS}><p:cSld><p:spTree>{TREE}</p:spTree></p:cSld>{CLRMAP}<p:sldLayoutIdLst><p:sldLayoutId id="2147483649" r:id="rId1"/></p:sldLayoutIdLst></p:sldMaster>', "presentationml.slideMaster")
        z.writestr("ppt/slideMasters/_rels/slideMaster1.xml.rels", rels([("slideLayout", "../slideLayouts/slideLayout1.xml"), ("theme", "../theme/theme1.xml")]))
        part("ppt/slideLayouts/slideLayout1.xml", f'{head}<p:sldLayout {NS} type="blank"><p:cSld name="Blank"><p:spTree>{TREE}</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sldLayout>', "presentationml.slideLayout")
        z.writestr("ppt/slideLayouts/_rels/slideLayout1.xml.rels", rels([("slideMaster", "../slideMasters/slideMaster1.xml")]))
        part("ppt/notesMasters/notesMaster1.xml", f'{head}<p:notesMaster {NS}><p:cSld><p:spTree>{TREE}</p:spTree></p:cSld>{CLRMAP}</p:notesMaster>', "presentationml.notesMaster")
        z.writestr("ppt/notesMasters/_rels/notesMaster1.xml.rels", rels([("theme", "../theme/theme2.xml")]))
        for name in sorted(media):
            z.write(ASSETS / name, f"ppt/media/{name}", zipfile.ZIP_STORED)
        z.writestr("_rels/.rels", rels([("officeDocument", "ppt/presentation.xml")]))
        types = "".join(f'<Default Extension="{k}" ContentType="{v}"/>' for k, v in MIME.items())
        z.writestr("[Content_Types].xml", f'{head}<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
                   f'<Default Extension="xml" ContentType="application/xml"/>{types}{"".join(overrides)}</Types>')
    return final
