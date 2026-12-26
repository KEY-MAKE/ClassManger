"""Convert one exam PDF to inline Word paragraphs. Protocol is consumed by ExamPdfImporter."""
import io
import json
import os
from pathlib import Path
import re
import sys


def emit(message):
    print("STEP|" + message, flush=True)


def require(packages):
    print("INSTALL|" + tag + "|" + "|".join(packages), flush=True)
    raise SystemExit(12)


def load_modules():
    global fitz, Document, Pt, qn
    missing = []
    try:
        try:
            import pymupdf as fitz
        except ImportError:
            import fitz
        if not hasattr(fitz, "Page") or not hasattr(fitz.Page, "get_image_info"):
            raise ImportError("PyMuPDF unavailable")
    except ImportError:
        missing.append("PyMuPDF")
    try:
        from docx import Document
        from docx.shared import Pt
        from docx.oxml.ns import qn
    except ImportError:
        missing.append("python-docx")
    if missing:
        require(missing)


def load_ocr():
    global np, cv2
    try:
        import cv2
        import numpy as np
        from rapidocr_onnxruntime import RapidOCR
    except ImportError:
        require(["rapidocr-onnxruntime"])
    emit("正在加载本机中英文 OCR 模型…")
    return RapidOCR(intra_op_num_threads=2, inter_op_num_threads=1)


def text_content(page):
    # Work in displayed page points even when the PDF has a rotation transform.
    data = page.get_text("dict", flags=fitz.TEXTFLAGS_DICT & ~fitz.TEXT_PRESERVE_IMAGES)
    lines = []
    for block in data["blocks"]:
        for line in block.get("lines", []):
            text = "".join(span["text"] for span in line["spans"]).strip()
            box = fitz.Rect(line["bbox"]) * page.rotation_matrix
            if text and not box.is_empty:
                lines.append((box, text))
    return lines


def is_page_number(box, text, page_rect):
    # A scanned page may have a perfectly selectable footer over a broken image.
    margin = box.y1 < page_rect.height * .09 or box.y0 > page_rect.height * .91
    return margin and re.fullmatch(
        r"[-—·]*第?\d{1,4}页?(?:(?:共|/)\d{1,4}页?)?[-—·]*", re.sub(r"\s+", "", text)) is not None


def align_scan_rows(lines, column_split=None):
    """OCR often returns A. and its answer in separate, slightly offset rectangles."""
    rows = []
    for box, text in sorted(lines, key=lambda pair: pair[0].y0 + pair[0].y1):
        if rows:
            anchor = rows[-1][0][0]
            offset = abs((anchor.y0 + anchor.y1 - box.y0 - box.y1) / 2)
            if offset <= .45 * min(anchor.height, box.height):
                rows[-1].append((box, text))
                continue
        rows.append([(box, text)])

    result = []
    marker = re.compile(r"(\d{1,3}|[A-HＡ-Ｈ])[.。．、)）]$")
    for row in rows:
        top = min(box.y0 for box, _ in row)
        previous = False
        for box, text in sorted(row, key=lambda pair: pair[0].x0):
            box = fitz.Rect(box.x0, top, box.x1, box.y1)
            text = re.sub(r"^([A-HＡ-Ｈ])[．。]\s*(?=\S)", r"\1. ", text)
            if (previous and box.x0 >= result[-1][0].x0
                    and not (column_split and result[-1][0].x1 < column_split < box.x0)
                    and box.x0 - result[-1][0].x1 < 1.65 * min(box.height, result[-1][0].height)):
                label, prior = result.pop()
                box = label | box
                prefix = marker.fullmatch(prior)
                if prefix and not marker.fullmatch(text):
                    text = prefix[1] + ". " + text
                else:
                    space = " " if prior[-1:].isascii() and text[:1].isascii() and prior[-1:].isalnum() and text[:1].isalnum() else ""
                    text = prior + space + text
            result.append((box, text))
            previous = True
    return result


def union_nearby(rectangles, gap):
    """Join paths belonging to one diagram without joining pictures far apart."""
    groups = []
    for rect in sorted(rectangles, key=lambda b: b.y0):
        rest = []
        for group in groups:
            if (rect + (-gap, -gap, gap, gap)).intersects(group):
                rect |= group
            else:
                rest.append(group)
        groups = rest + [rect]
    return groups


def graphic_regions(page, images):
    # Render the composite region, not the raw image stream. This also keeps masks,
    # labels, arrowheads, vector geometry and multiple overlapping image tiles.
    area = page.rect.get_area()
    rectangles = [box for box in images if box.width >= 8 and box.height >= 8
                  and box.get_area() < area * .60]
    suspicious = False
    paths = page.get_drawings()
    if len(paths) > 500:
        # Outlined fonts or a very complex map. The original is kept for review.
        return rectangles, True
    for path in paths:
        box = fitz.Rect(path["rect"]) * page.rotation_matrix
        if box.width < 2 and box.height < 2:
            continue
        if box.get_area() > area * .60:
            suspicious = True
            continue
        # Give a vertical/horizontal line some area before merging touching paths.
        rectangles.append(box + (-.6, -.6, .6, .6))
    figures = []
    for box in union_nearby(rectangles, 5):
        if box.width < 10 or box.height < 8:
            continue
        if box.get_area() > area * .60:
            suspicious = True
            continue
        figures.append(box)
    return figures, suspicious


def raster(page):
    scale = min(3.25, 2200 / max(page.rect.width, page.rect.height))
    pix = page.get_pixmap(matrix=fitz.Matrix(scale, scale), colorspace=fitz.csRGB, alpha=False)
    image = np.frombuffer(pix.samples, dtype=np.uint8).reshape(pix.height, pix.width, 3)
    return cv2.cvtColor(image, cv2.COLOR_RGB2BGR), scale


def scan_regions(image, lines, scale):
    """Find non-text residue after masking OCR polygons; crop the *unmasked* page."""
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    mask = cv2.threshold(gray, 210, 255, cv2.THRESH_BINARY_INV)[1]
    height, width = mask.shape
    for box, _ in lines:
        x0, y0, x1, y1 = [round(v * scale) for v in box]
        cv2.rectangle(mask, (x0 - 2, y0 - 2), (x1 + 2, y1 + 2), 0, -1)
    # Ignore page edges and dust. Broken dashes in scanned schematics must still join.
    margin = max(2, round(min(width, height) * .008))
    mask[:margin, :] = mask[-margin:, :] = 0
    mask[:, :margin] = mask[:, -margin:] = 0
    kernel = cv2.getStructuringElement(cv2.MORPH_RECT, (max(3, round(4 * scale)),) * 2)
    connected = cv2.dilate(mask, kernel)
    candidates = []
    for contour in cv2.findContours(connected, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)[-2]:
        x, y, w, h = cv2.boundingRect(contour)
        if w < 12 * scale or h < 10 * scale or w * h < 350 * scale ** 2:
            continue
        if cv2.countNonZero(mask[y:y+h, x:x+w]) < 30 * scale ** 2:
            continue
        candidates.append(fitz.Rect(x / scale, y / scale, (x + w) / scale, (y + h) / scale))
    return union_nearby(candidates, 8)


def text_region_rows(page, box, typical):
    """按实际字形行拆分纯文字区域；网格、长竖线和大块几何笔画不得变成正文。"""
    clip = (box + (-1, -1, 1, 1)) & page.rect
    if clip.is_empty:
        return []
    zoom = 2
    pix = page.get_pixmap(matrix=fitz.Matrix(zoom, zoom), clip=clip, colorspace=fitz.csGRAY, alpha=False)
    ink = cv2.threshold(np.frombuffer(pix.samples, np.uint8).reshape(pix.height, pix.width),
                        210, 255, cv2.THRESH_BINARY_INV)[1]
    height, width = ink.shape
    if height < 4 or width < 8:
        return []
    # 下划线可与文字同处；表格竖线、框图和带轴的示意图保持图片。
    vertical = cv2.morphologyEx(ink, cv2.MORPH_OPEN,
        cv2.getStructuringElement(cv2.MORPH_RECT, (1, max(12, round(typical * zoom * 2.1)))))
    if cv2.countNonZero(vertical) > max(10, height * .5):
        return []
    horizontal = cv2.morphologyEx(ink, cv2.MORPH_OPEN,
        cv2.getStructuringElement(cv2.MORPH_RECT, (max(12, round(typical * zoom * 3)), 1)))
    body = cv2.subtract(ink, horizontal)
    _, _, stats, _ = cv2.connectedComponentsWithStats(body)
    glyphs = [s for s in stats[1:] if typical * zoom * .32 <= s[3] <= typical * zoom * 1.9
              and s[2] <= typical * zoom * 2.4 and s[4] >= 5]
    if len(glyphs) < 2:
        return []
    # 图中即便有文字标签，图形笔画仍占有明显面积，不应只读标签就删除整幅图。
    text_bands = np.zeros(height, dtype=bool)
    for g in glyphs:
        text_bands[g[1]:g[1]+g[3]] = True
    text_ink = sum(int(s[4]) for s in stats[1:]
        if s[3] <= typical * zoom * 1.9 and s[2] <= typical * zoom * 2.4 and
        np.any(text_bands[s[1]:s[1]+s[3]]))
    if text_ink < cv2.countNonZero(body) * .78:
        return []
    if box.height <= max(24, typical * 2.05):
        # 单行沿用完整残留框，不能按字形紧裁掉 A.、引号、标点和下划线。
        return [box]
    rows = []
    for s in sorted(glyphs, key=lambda s: s[1] + s[3] / 2):
        mid = s[1] + s[3] / 2
        if rows and any(
                min(s[1]+s[3], prior[1]+prior[3]) > max(s[1], prior[1]) for prior in rows[-1][1]):
            rows[-1][1].append(s)
        else:
            rows.append((mid, [s]))
    if any(len(items) < 2 for _, items in rows):
        return []
    result = []
    for _, items in rows:
        x0, y0 = min(s[0] for s in items), min(s[1] for s in items)
        x1, y1 = max(s[0]+s[2] for s in items), max(s[1]+s[3] for s in items)
        if x1-x0 < (y1-y0) * 1.15:
            return []
        result.append(fitz.Rect(box.x0, max(clip.y0, clip.y0+y0/zoom-1.5),
                                box.x1, min(clip.y1, clip.y0+y1/zoom+1.5)))
    return result


def recover_text_regions(page, image, lines, figures, scale, ocr, issues=None):
    """多行文字先分行再补识别。不能确认时保留原图，并留下可定位的质量记录。"""
    heights = sorted(b.height for b, text in lines if len(text) >= 5 and 4 <= b.height <= 40)
    typical = heights[len(heights) // 2] if heights else 12
    recovered, kept = list(lines), []
    restored_count = 0
    split = detect_columns(lines, page.rect.width)
    attempts = 0
    for box in figures:
        parts = [box]
        if split and box.x0 < split-3 < split+3 < box.x1 and box.height > max(24, typical * 2.05):
            gutter = fitz.Rect(split-2, box.y0, split+2, box.y1) & page.rect
            pix = page.get_pixmap(matrix=fitz.Matrix(2, 2), clip=gutter, colorspace=fitz.csGRAY, alpha=False)
            if (np.frombuffer(pix.samples, np.uint8) < 210).mean() < .015:
                parts = [fitz.Rect(box.x0, box.y0, split, box.y1),
                         fitz.Rect(split, box.y0, box.x1, box.y1)]
            else:
                kept.append(box)
                if issues is not None:
                    issues.append(dict(Code="uncertain_column_region", Box=list(box),
                        Message="跨栏区域无法安全拆分，已保留原图，请核对阅读顺序。"))
                continue
        groups = [text_region_rows(page, part, typical) for part in parts]
        rows = [row for group in groups for row in group] if all(groups) else []
        if not rows:
            kept.append(box)
            if issues is not None and (box.get_area() > page.rect.get_area() * .60 or
                    (box.height <= max(24, typical * 2.05) and box.width > box.height * 2.8)):
                issues.append(dict(Code="unclassified_region", Box=list(box),
                    Message="保留了一处尚不能确定为正文或图示的区域，请对照原页核对。"))
            continue
        if attempts + len(rows) > 96:
            kept.append(box)
            if issues is not None:
                issues.append(dict(Code="text_recovery_budget", Box=list(box),
                    Message="疑似文字区域超过本页本地补识别预算，原图保留，需核对。"))
            continue
        attempts += len(rows)
        # 以整个候选为事务，任一行不可信就保留整幅原图，防止部分识别吞掉其余文字。
        candidate, remaining = _recover_text_lines(page, image, recovered, rows, scale, ocr)
        if remaining:
            kept.append(box)
            if issues is not None:
                issues.append(dict(Code="unresolved_text_region", Box=list(box),
                    Message="疑似正文未能可靠恢复为文字，已保留原图，请对照原页校对。"))
        else:
            recovered = candidate
            restored_count += len(rows)
    if restored_count:
        emit(f"已将 {restored_count} 处漏识别文字恢复为正文，未当作题图。")
    return recovered, kept


def _recover_text_lines(page, image, lines, figures, scale, ocr):
    """OCR 遗留的楷体、划线句和短文字条必须先补识别，不能直接当题图。"""
    heights = sorted(b.height for b, text in lines if len(text) >= 5 and 4 <= b.height <= 40)
    typical = heights[len(heights) // 2] if heights else 12
    recovered, kept = [], []
    split = detect_columns(lines, page.rect.width)
    for box in figures:
        # 表格、地图、示意图通常跨越多行，保持完整原图。这里仅检查单行文字高度。
        if box.height > max(24, typical * 2.05) or box.width < box.height * 1.15:
            kept.append(box)
            continue
        clip = (box + (-1.2, -1, 1.2, 1)) & page.rect
        same_column = [(b, t) for b, t in lines + recovered
                       if not split or (b.x0 >= split) == (box.x0 >= split)]
        lefts = [b.x0 for b, t in same_column if len(t) >= 7]
        column_left = min(lefts) if lefts else box.x0
        if box.x0 - column_left < 3 * typical:
            # 单独的 A./B. 常被漏掉，补识别必须覆盖实际整行，不能只取正文残留框。
            row = [b for b, _ in same_column if
                   abs((b.y0 + b.y1 - box.y0 - box.y1) / 2) < .48 * max(box.height, b.height)]
            clip.x0 = max(0, column_left - 2)
            if row:
                clip.x0 = min(clip.x0, min(b.x0 for b in row) - 1)
                clip.x1 = max(clip.x1, max(b.x1 for b in row) + 1)
                clip.y0 = min(clip.y0, min(b.y0 for b in row) - 1)
                clip.y1 = max(clip.y1, max(b.y1 for b in row) + 1)
            clip &= page.rect
        pix = page.get_pixmap(matrix=fitz.Matrix(3.25, 3.25), clip=clip, colorspace=fitz.csRGB, alpha=False)
        crop = cv2.cvtColor(np.frombuffer(pix.samples, np.uint8).reshape(pix.height, pix.width, 3), cv2.COLOR_RGB2BGR)
        gray = cv2.cvtColor(crop, cv2.COLOR_BGR2GRAY)
        ink = cv2.threshold(gray, 210, 255, cv2.THRESH_BINARY_INV)[1]
        _, _, stats, _ = cv2.connectedComponentsWithStats(ink)
        # 至少两个字形，拒绝单个三角形、箭头或一条横线等几何对象。
        glyphs = [s for s in stats[1:] if s[3] >= crop.shape[0] * .27 and
                  s[2] <= crop.shape[0] * 2.4 and s[4] >= 8]
        if len(glyphs) < 2:
            kept.append(box)
            continue
        try:
            result, _ = ocr(crop, use_det=False, use_cls=False)
            value, score = result[0][:2] if result else ("", 0)
        except Exception:
            kept.append(box)
            continue
        value = re.sub(r"[\x00-\x1f]", "", value).strip()
        chinese = len(re.findall(r"[\u3400-\u9fff]", value))
        latin = len(re.findall(r"[A-Za-z]", value))
        if score < .72 or not (chinese >= 2 or (latin >= 6 and len(glyphs) >= 4)):
            kept.append(box)
            continue
        def covered(item):
            b, _ = item
            return (clip.x0 <= (b.x0 + b.x1) / 2 <= clip.x1 and
                    abs((b.y0 + b.y1 - clip.y0 - clip.y1) / 2) < .48 * max(clip.height, b.height))
        # 补识别不能抹掉已有的选项标记、题号或可靠正文。
        compact = lambda t: re.sub(r"[\W_]", "", t).casefold()
        from difflib import SequenceMatcher
        value_key = compact(value)
        previous = [t for item in lines + recovered if covered(item) for _, t in [item]]
        if any((len(compact(t)) >= 6 and compact(t) not in value_key and
                SequenceMatcher(None, compact(t), value_key).ratio() < .85) or
               (re.fullmatch(r"(?:[A-HＡ-Ｈ]|\d{1,3})[.．、)）]", t.strip()) and
                not value_key.startswith(compact(t))) for t in previous):
            kept.append(box)
            continue
        lines = [item for item in lines if not covered(item)]
        recovered = [item for item in recovered if not covered(item)]
        recovered.append((clip, value))
    return lines + recovered, kept


def detect_columns(lines, width):
    """Reliable centre gutter only. Keep headings above both columns in front."""
    # Tables and side-by-side choices also have a central gap, but read by row.
    prose = [box for box, text in lines if len(text) > 3
             and not re.match(r"^[（(]?[A-HＡ-Ｈ][.)）．、]", text)]
    if len(lines) < 6 or len(prose) < 3:
        return None
    best = None
    for percent in range(43, 58):
        x = width * percent / 100
        left = [box for box, _ in lines if box.x1 < x - 3]
        right = [box for box, _ in lines if box.x0 > x + 3]
        if min(len(left), len(right)) < max(3, .19 * len(lines)):
            continue
        if not any(box.x0 > x + 3 for box in prose) or not any(box.x1 < x - 3 for box in prose):
            continue
        if len(left) + len(right) < .80 * len(lines):
            continue
        if min(max(b.y1 for b in left), max(b.y1 for b in right)) <= max(min(b.y0 for b in left), min(b.y0 for b in right)):
            continue
        rank = len(left) + len(right), min(len(left), len(right)), -abs(percent - 50)
        if best is None or rank > best[0]:
            best = rank, x
    return best[1] if best else None


def order(items, split):
    """Sort the page by column. A full-width line or picture breaks the flow."""
    pending = []
    for item in sorted(items, key=lambda v: (round(v[0].y0 / 4), v[1] is None, v[0].x0)):
        box = item[0]
        if split is None:
            yield item
        elif box.x0 < split - 3 and box.x1 > split + 3:
            yield from sorted(pending, key=lambda v: v[0].x0 >= split)
            pending = []
            yield item
        else:
            pending.append(item)
    if pending:
        yield from sorted(pending, key=lambda v: v[0].x0 >= split)


def answer_tables(lines):
    """Find rows of ‘题号 / 答案’. Their A, B, … are data, not diagram labels."""
    headers = [box for box, text in lines if re.match(r"^题号[:：]?\d*$", re.sub(r"\s+", "", text))]
    answers = [box for box, text in lines if re.match(
        r"^(?:参考)?答案[:：]?[A-H]*$", re.sub(r"\s+", "", text), re.I)]
    regions = []
    for header in headers:
        below = [box for box in answers if abs(box.x0 - header.x0) < 30 and 0 < box.y0 - header.y0 < 75]
        if not below:
            continue
        answer = min(below, key=lambda b: b.y0)
        area = header | answer
        for box, text in lines:
            if (box.x0 > header.x0 and header.y0 - 3 <= (box.y0 + box.y1) / 2 <= answer.y1 + 3
                    and re.fullmatch(r"[A-Ha-h0-9\s]+", text)):
                area |= box
        regions.append(area)
    return regions


def attach_labels(lines, figures, page_rect, tables):
    """Keep short axis / vertex labels inside the crop, not as separate Word options."""
    expanded = [fitz.Rect(box) for box in figures]
    areas = [box + (-9, -9, 9, 9) for box in expanded]
    body = []
    for label, text in lines:
        # Use the original extent, never a growing one that would absorb a text row.
        # Punctuated question and answer markers remain ordinary paragraphs.
        if (len(text) <= 6 and label.width <= 48 and not any(area.intersects(label) for area in tables)
                and re.fullmatch(r"[A-Za-z0-9\u0370-\u03ff\u4e00-\u9fff°′″+−²³]{1,6}", text)):
            matches = [idx for idx, area in enumerate(areas) if area.intersects(label)]
            if len(matches) == 1:
                expanded[matches[0]] |= label
                continue
        body.append((label, text))
    return body, expanded


def output_page(doc, page, lines, figures, split, number):
    # Keep each line in its own editable Word paragraph so that an option, question
    # number or multi-column break cannot disappear into the preceding paragraph.
    events = list(lines) + [(box, None) for box in figures]
    count = 0
    first_paragraph = len(doc.paragraphs)
    for box, text in order(events, split):
        if text is not None:
            clean = re.sub(r"[\x00-\x08\x0b-\x0c\x0e-\x1f\ufffe\uffff]", "", text).strip()
            if clean:
                doc.add_paragraph(clean)
            continue
        clip = (box + (-7, -7, 7, 7)) & page.rect
        if clip.is_empty:
            continue
        zoom = min(3, 1800 / max(clip.width, clip.height))
        pix = page.get_pixmap(matrix=fitz.Matrix(zoom, zoom), clip=clip, colorspace=fitz.csRGB, alpha=False)
        # Restrict both dimensions; a portrait chart must also fit on one Word page.
        width = min(430, max(36, clip.width), 510 * clip.width / clip.height)
        picture = doc.add_picture(io.BytesIO(pix.tobytes("png")), width=Pt(width))
        picture._inline.docPr.set("descr", f"原 PDF 第 {number} 页题图")
        count += 1
    if len(doc.paragraphs) > first_paragraph:
        # 标准 Word 书签可在整理后继续对应原扫描页，空页不添加可见文字。
        from docx.oxml import OxmlElement
        p = doc.paragraphs[first_paragraph]._p
        start, end = OxmlElement("w:bookmarkStart"), OxmlElement("w:bookmarkEnd")
        start.set(qn("w:id"), str(900000 + number))
        start.set(qn("w:name"), f"_cm_pdf_page_{number:04d}")
        end.set(qn("w:id"), str(900000 + number))
        p.insert(0, start)
        p.append(end)
    return count


def supplement_english(page, recognized):
    """Use the English OCR for dense scans. Preserve the bilingual reader's headings and diagram labels."""
    if not Path("eng.traineddata").is_file() or sum(len(re.findall("[a-zA-Z]", t)) for _, t in recognized) < 360:
        return recognized
    import gzip
    global common_words
    if "common_words" not in globals():
        with gzip.open("words.tsv.gz", "rt", encoding="utf-8") as words:
            common_words = {line.split("\t")[0] for line in words}

    def quality(t):
        tokens = re.findall("[A-Za-z]+", t.lower())
        return sum(len(w) + 1 if w in common_words else -len(w)*.55 for w in tokens) - t.count("|") * 2

    def combine(text, other):
        # Same printed line, two OCR readings. Adopt only an aligned, attested dictionary
        # word. Do not replace identifiers, numbers or the original Chinese gloss by a guess.
        from difflib import SequenceMatcher
        words = list(re.finditer(r"[A-Za-z]+", text))
        alt = re.findall(r"[A-Za-z]+", other)
        tokens = [m[0].lower() for m in words]
        if not tokens or not alt:
            return text
        alternatives = [t.lower() for t in alt]
        changes = []
        for tag, a, b, c, d in SequenceMatcher(None, tokens, alternatives, autojunk=False).get_opcodes():
            if tag != "replace" or b-a != d-c:
                continue
            for i, j in zip(range(a,b),range(c,d)):
                w, v = tokens[i], alternatives[j]
                if (len(w) >= 4 and w not in common_words and v in common_words and
                        abs(len(w)-len(v)) <= 2 and SequenceMatcher(None,w,v).ratio() >= .70):
                    changes.append((words[i].start(),words[i].end(),alt[j]))
        for a,b,v in reversed(changes):
            text = text[:a] + v + text[b:]
        # In English reading passages a Chinese annotation in brackets should survive the English pass.
        gloss = re.findall(r"[（(]([\u4e00-\u9fff]{1,8})[）)]", other)
        if len(gloss) == 1 and len(re.findall(r"\([^()]{1,10}\)", text)) == 1:
            text = re.sub(r"\([^()]{1,10}\)", "（" + gloss[0] + "）", text)
        return text

    width, height = page.rect.width, page.rect.height
    split = detect_columns(recognized, width)
    if split is None and width > height * 1.26 and sum(b.x0 < width / 2 < b.x1 for b, _ in recognized) < len(recognized)*.08:
        split = width / 2
    ranges = [(0, split), (split, width)] if split else [(0, width)]
    result = list(recognized)
    for left, right in ranges:
        # Exclude the binding and margins, OCR each printed page separately.
        content = [box for box, t in recognized if box.x0 >= left-4 and box.x1 <= right+4 and len(t) >= 9 and box.y0 < height*.89]
        if not content:
            continue
        clip = fitz.Rect(max(left, min(b.x0 for b in content)-9), 0, min(right,max(b.x1 for b in content)+9), height*.93)
        zoom = min(3.56, 3050 / max(clip.height, clip.width))
        pix = page.get_pixmap(matrix=fitz.Matrix(zoom, zoom), clip=clip, colorspace=fitz.csRGB, alpha=False)
        # A small blur suppresses compression noise in high-contrast phone scans.
        if min(pix.width,pix.height) >= 900:
            data = np.frombuffer(pix.samples, np.uint8).reshape(pix.height,pix.width,3)
            data = cv2.GaussianBlur(data, (5,5), .88)
            pix = fitz.Pixmap(fitz.csRGB, pix.width, pix.height, data.tobytes(), 0)
        pix.set_dpi(round(72*zoom),round(72*zoom))
        # Relative tessdata path also works under Chinese Windows profile paths.
        with fitz.open("pdf", pix.pdfocr_tobytes(language="eng", tessdata=".")) as layer:
            p = layer[0]
            groups = []
            for box, text in sorted(text_content(p), key=lambda item: item[0].y0):
                box = fitz.Rect(clip.x0 + box.x0 * clip.width / p.rect.width, clip.y0 + box.y0 * clip.height / p.rect.height,
                                clip.x0 + box.x1 * clip.width / p.rect.width, clip.y0 + box.y1 * clip.height / p.rect.height)
                if groups and abs(groups[-1][0][0].y0-box.y0) < max(box.height*.48,2.5):
                    groups[-1].append((box,text))
                else:
                    groups.append([(box,text)])
            for row in groups:
                row.sort(key=lambda item:item[0].x0)
                box = fitz.Rect(row[0][0])
                for b, _ in row[1:]:
                    box |= b
                text = " ".join(t for _,t in row)
                matches = [(b,t) for b,t in result if left <= (b.x0+b.x1)/2 < right and
                           abs((b.y0+b.y1-box.y0-box.y1)/2) < .49*max(b.height,box.height) and b.x0 < box.x1+2 and b.x1 > box.x0-2]
                old = " ".join(t for b,t in sorted(matches,key=lambda item:item[0].x0))
                if len(re.findall("[一-龥]",old)) > 2 or len(text) < 5:
                    continue
                if not old and not (quality(text)>10 and (text.endswith("?") or re.match(r"^\d{1,2}[.]\s",text) or
                        (len(text.split()) >= 6 and quality(text)>24 and
                         not any(abs((b.y0+b.y1-box.y0-box.y1)/2)<.74*max(b.height,box.height)
                                 and left <= (b.x0+b.x1)/2 < right for b,t in result)))):
                    continue
                if len(text) < .82*len(old) or (old and quality(text) < quality(old)+1):
                    continue
                if re.match(r"^\d{1,2}\.",old) and not re.match(r"^\d{1,2}\.",text):
                    continue
                if re.search(r"[A-D][.．]",old) and len(re.findall("[A-D][.．]",old)) > len(re.findall("[A-D][.．]",text)):
                    continue
                if re.search(r"\d{2}",old) and any(n not in text for n in re.findall(r"\d{2}",old)):
                    continue
                text = combine(text, old)
                for pair in matches:
                    result.remove(pair)
                result.append((box,text))
    emit("已按英文词汇匹配度合并两种识别结果。请对照扫描原页复核。")
    return result


def main(source):
    load_modules()
    doc = Document()
    style = doc.styles["Normal"]
    style.font.name = "宋体"
    style.element.rPr.rFonts.set(qn("w:eastAsia"), "宋体")
    style.font.size = Pt(12)
    style.paragraph_format.space_after = Pt(4)
    style.paragraph_format.line_spacing = 1.2
    review, unreadable, issues = [], [], []
    count = scans = 0
    ocr = None
    with fitz.open(source) as pdf:
        if pdf.needs_pass:
            raise ValueError("PDF 已加密，请先解除打开密码。")
        if len(pdf) == 0:
            raise ValueError("PDF 没有页面。")
        total = len(pdf)
        for number, page in enumerate(pdf, 1):
            page_issues = []
            emit(f"正在提取第 {number}/{total} 页文字与题图…")
            lines = text_content(page)
            images = [fitz.Rect(i["bbox"]) * page.rotation_matrix for i in page.get_image_info()]
            text = "".join(t for _, t in lines)
            # A scan is sometimes several horizontal image strips rather than one bitmap.
            backdrop = sum((b & page.rect).get_area() for b in images) > page.rect.get_area() * .60
            # A page-sized image with only a selectable page number/header still needs OCR.
            bad_text = len(re.findall(r"[\x00\ufffd\ue000-\uf8ff]", text)) > max(1, len(text) * .06)
            scan = not text or bad_text or (backdrop and len(text) < 85)
            needs_review = backdrop or scan
            if scan and not text and not images and not page.get_drawings():
                # Blank duplex backs don't require OCR or stop the rest of the exam.
                figures = []
            elif scan:
                scans += 1
                if ocr is None:
                    ocr = load_ocr()
                emit(f"正在识别第 {number}/{total} 页扫描件并定位图示…")
                image, scale = raster(page)
                recognized = []
                try:
                    result, _ = ocr(image)
                    for points, value, _score in result or []:
                        if value.strip():
                            xs, ys = zip(*points)
                            box = fitz.Rect(min(xs) / scale, min(ys) / scale, max(xs) / scale, max(ys) / scale)
                            recognized.append((box, value.strip()))
                except Exception as exc:
                    emit(f"第 {number} 页 OCR 异常，已保留原页，请手工核对。{type(exc).__name__}")
                    unreadable.append(number)
                if recognized:
                    try:
                        recognized = supplement_english(page, recognized)
                    except Exception as exc:
                        emit(f"英文二次识别不可用，沿用基础识别。{type(exc).__name__}")
                    lines = recognized
                if (number not in unreadable and all(
                        is_page_number(box, value, page.rect) for box, value in recognized)
                        and (image < 220).any()):
                    unreadable.append(number)
                figures = scan_regions(image, lines, scale)
                if recognized:
                    lines, figures = recover_text_regions(page, image, lines, figures, scale, ocr, page_issues)
                    recognized = lines
                if recognized:
                    lines = align_scan_rows(recognized, detect_columns(recognized, page.rect.width))
                    if sum(len(re.findall("[a-zA-Z]", t)) for _,t in lines) > 400:
                        # Ignore corner scanner ads and the binding line, leaving diagrams intact.
                        # 位置和尺寸不能证明图片无意义，底部插图和细长图示也必须保留。
                        lines = [(b,t) for b,t in lines if not ((b.x1 < page.rect.width*.10 or
                            b.x0 > page.rect.width*.90 or b.y0 > page.rect.height*.90) and re.fullmatch(
                            r"装|订|线|[.·。]{3,}|扫描全能王创建|(?:英语)?第?\d{1,2}页[（(]共\d{1,2}页[）)]",
                            re.sub(r"\s+","",t)))]
            else:
                figures, suspicious = graphic_regions(page, images)
                needs_review |= suspicious
                if backdrop or suspicious:
                    # Searchable scans retain their accurate embedded text layer and
                    # still need raster analysis to recover figures behind that layer.
                    if ocr is None:
                        ocr = load_ocr()
                    image, scale = raster(page)
                    # 搜索型扫描件的整页/分条背景不是题图；只从屏蔽文字后的残留提取图示。
                    # 再次并入背景位图会把已经识别的整栏正文重新变成图片。
                    residue = scan_regions(image, lines, scale)
                    figures = residue if backdrop else union_nearby(figures + residue, 5)
                    lines, figures = recover_text_regions(page, image, lines, figures, scale, ocr, page_issues)
            for issue in page_issues:
                issue["Page"] = number
                emit(f"第 {number} 页待复核：{issue['Message']}")
            issues.extend(page_issues)
            tables = answer_tables(lines)
            needs_review |= bool(tables)
            lines, figures = attach_labels(lines, figures, page.rect, tables)
            split = None if tables else detect_columns(lines, page.rect.width)
            extracted = output_page(doc, page, lines, figures, split, number)
            count += extracted
            if needs_review or page_issues or split is not None or (not extracted and re.search("如图|示意图|下图|读图|见图|右图|左图", text)):
                review.append(number)
                Path("review").mkdir(exist_ok=True)
                # Keep a local line index next to the snapshot. The lesson will embed only
                # matched positions, never an extra copy of the OCR text or file paths.
                index = {
                    "Split": round(split / page.rect.width, 5) if split else 0,
                    "Lines": [{"Text": text, "Top": round(b.y0 / page.rect.height, 5),
                               "Right": bool(split and b.x0 >= split)}
                              for b, text in order(lines, split) if len(text) >= 6]
                }
                Path(f"review/第{number:04d}页.json").write_text(json.dumps(index, ensure_ascii=False), encoding="utf-8")
                factor = min(3.6, 3000 / max(page.rect.width, page.rect.height))
                page.get_pixmap(matrix=fitz.Matrix(factor, factor), colorspace=fitz.csRGB,
                                alpha=False).save(f"review/第{number:04d}页.png")
    if not unreadable and not any(p.text.strip() for p in doc.paragraphs):
        unreadable = list(range(1, total + 1))
    doc.save("result.docx")
    report = dict(Pages=total, OcrPages=scans, Figures=count, ReviewPages=review,
                  UnreadablePages=unreadable, QualityIssues=issues, AlgorithmVersion=2)
    Path("report.json").write_text(json.dumps(report), encoding="utf-8")


if __name__ == "__main__":
    tag = f"{sys.version_info.major}{sys.version_info.minor}"
    sys.path.insert(0, os.path.join(sys.argv[2], tag))
    try:
        main(sys.argv[1])
    except Exception as error:
        print("ERROR|" + str(error).replace("\n", " "), flush=True)
        raise SystemExit(1)
