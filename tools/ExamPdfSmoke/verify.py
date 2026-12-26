"""Offline importer test: python -X utf8 tools/ExamPdfSmoke/verify.py [--output DIR].

Requires PyMuPDF, python-docx and rapidocr-onnxruntime. Uses synthetic PDFs only.
"""
import argparse
import json
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory

try:
    import pymupdf as fitz
except ImportError:
    import fitz
from docx import Document


ENGINE = Path(__file__).resolve().parents[2] / "ClassManager.App/Assets/engine/exam_pdf_import.py"


def question(page, text, top):
    page.insert_text((70, top), text, fontname="china-s", fontsize=17)
    page.draw_polyline([(100, top + 100), (225, top + 100), (100, top + 30),
                        (100, top + 100)], color=(0, 0, 0), width=2)
    page.insert_text((92, top + 26), "A")
    page.insert_text((231, top + 101), "B")
    page.insert_text((88, top + 104), "C")
    page.insert_text((70, top + 150), "请选择正确的答案", fontname="china-s", fontsize=17)


def fixture(source):
    with fitz.open() as pdf:
        page = pdf.new_page()
        question(page, "第一题：如图所示，请计算三角形的面积。", 80)
        page.insert_text((70, 300), "2. Estimate the area of the circle.")
        with fitz.open() as bitmap:
            drawing = bitmap.new_page(width=150, height=95)
            drawing.draw_circle((75, 45), 35, color=(0, 0, 0), fill=(0.9, 0.5, 0.3))
            page.insert_image(fitz.Rect(70, 330, 220, 425), stream=drawing.get_pixmap().tobytes())
        page.insert_text((70, 460), "A. 25   B. 45   C. 65   D. 85")
        # Actual scan, no text layer except for a page number.
        with fitz.open() as scan:
            original = scan.new_page()
            question(original, "3. 根据下图，选择正确的选项。", 80)
            original.insert_text((70, 265), "A. 方形     B. 三角形     C. 圆形", fontname="china-s", fontsize=17)
            original.insert_text((70, 300), "请认真检查试卷", fontname="china-s", fontsize=17)
            page = pdf.new_page()
            for start in (0, 421):
                strip = fitz.Rect(0, start, 595, start + 421)
                page.insert_image(strip, stream=original.get_pixmap(matrix=fitz.Matrix(2, 2), clip=strip).tobytes())
            page.insert_text((294, 815), "3")
        page = pdf.new_page()
        for row in range(4):
            for x, column in [(70, "left"), (325, "right")]:
                page.insert_text((x, 80 + row * 26), f"{column} paragraph {row}")
        page = pdf.new_page()
        page.insert_text((70, 80), "请根据下图回答问题", fontname="china-s", fontsize=17)
        pdf.new_page()  # blank back of a double-sided document
        pdf.save(source, deflate=True)


def convert(source):
    source_bytes = source.read_bytes()
    subprocess.run([sys.executable, "-X", "utf8", "-u", ENGINE, source, source.parent / "packages"],
                   cwd=source.parent, check=True)
    assert source.read_bytes() == source_bytes
    report = json.loads((source.parent / "report.json").read_text(encoding="utf-8"))
    doc = Document(source.parent / "result.docx")
    paragraphs = []
    for paragraph in doc.paragraphs:
        pictures = paragraph._p.xpath(".//wp:inline")
        if pictures:
            assert len(pictures) == 1 and not paragraph.text
            paragraphs.append(pictures[0].docPr.get("descr"))
        else:
            paragraphs.append(paragraph.text)
    print(report, paragraphs, sep="\n")
    return report, paragraphs


def verify(folder):
    source = folder / "原卷 含题图.pdf"
    fixture(source)
    report, paragraphs = convert(source)
    assert report["Pages"] == 5 and report["OcrPages"] == 1
    assert report["Figures"] == 3 and report["UnreadablePages"] == []
    assert not ({"A", "B", "C"} & set(paragraphs)), "Diagram labels leaked as separate options"
    assert set(report["ReviewPages"]) >= {2, 3, 4}
    for page in report["ReviewPages"]:
        assert (folder / "review" / f"第{page:04d}页.png").is_file()
    joined = "\n".join(paragraphs)
    previous = -1
    for cue in ["第一题", "原 PDF 第 1 页题图", "请选择", "2. Estimate",
                "原 PDF 第 1 页题图", "A. 25", "根据下图", "原 PDF 第 2 页题图",
                "请选择", "A. 方形", "B. 三角形", "C. 圆形", "检查试卷",
                "left paragraph 3", "right paragraph 0", "回答问题"]:
        previous = joined.index(cue, previous + 1)

    # A horizontal answer key reads across rows. Don't absorb choices into the grid.
    answers = folder / "answers"
    answers.mkdir()
    rows = [("题号", "1", "2", "3", "4", "5", "6"), ("答案", "A", "D", "B", "C", "D", "B")]
    with fitz.open() as pdf:
        page = pdf.new_page()
        for row, cells in enumerate(rows):
            for col, value in enumerate(cells):
                x, y = 54 + col * 69, 96 + row * 28
                page.draw_rect(fitz.Rect(x, y, x + 69, y + 28), width=1)
                page.insert_text((x + 10, y + 18), value, fontname="china-s", fontsize=12)
        pdf.save(answers / "参考答案.pdf")
    report, paragraphs = convert(answers / "参考答案.pdf")
    assert report["UnreadablePages"] == [] and report["OcrPages"] == 0
    assert [t for t in paragraphs if not t.startswith("原 PDF")] == [*rows[0], *rows[1]]

    # A page with ink but no readable text must be reported, never silently omitted.
    unreadable = folder / "unreadable"
    unreadable.mkdir()
    with fitz.open() as pdf:
        page = pdf.new_page()
        page.draw_circle((300, 300), 100, color=(0, 0, 0), width=5)
        pdf.save(unreadable / "答案.pdf")
    report, _ = convert(unreadable / "答案.pdf")
    assert report["UnreadablePages"] == [1] and report["ReviewPages"] == [1]

    # Searchable scans made of half-page image strips must not reinsert their text as pictures.
    searchable = folder / "searchable"
    searchable.mkdir()
    with fitz.open() as pdf, fitz.open() as scan:
        original = scan.new_page()
        page = pdf.new_page()
        for row in range(20):
            value = f"{row+1}. This searchable reading paragraph must stay editable text."
            original.insert_text((60, 60+row*34), value, fontsize=12)
            page.insert_text((60, 60+row*34), value, fontsize=12, render_mode=3)
        for start in (0, 421):
            strip = fitz.Rect(0, start, 595, start+421)
            page.insert_image(strip, stream=original.get_pixmap(matrix=fitz.Matrix(2, 2), clip=strip).tobytes())
        pdf.save(searchable / "原卷.pdf")
    report, paragraphs = convert(searchable / "原卷.pdf")
    assert report["OcrPages"] == 0 and report["Figures"] == 0
    assert len(paragraphs) == 20 and report["QualityIssues"] == []

    large = folder / "large-diagram"
    large.mkdir()
    with fitz.open() as pdf:
        page = pdf.new_page()
        page.insert_text((60, 60), "1. Describe the large diagram below.", fontsize=12)
        page.draw_rect(fitz.Rect(30, 100, 565, 800), width=2)
        page.draw_line((30, 100), (565, 800), width=2)
        pdf.save(large / "原卷.pdf")
    report, paragraphs = convert(large / "原卷.pdf")
    assert report["Figures"] == 1 and report["UnreadablePages"] == []
    assert any(i["Code"] == "unclassified_region" for i in report["QualityIssues"])
    assert report["QualityIssues"][0]["Page"] == 1
    print("PDF import verified.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, help="Keep the fixtures and Word results in a new folder")
    target = parser.parse_args().output
    if target:
        target.mkdir(parents=True, exist_ok=False)
        verify(target.resolve())
    else:
        with TemporaryDirectory() as tmp:
            verify(Path(tmp).resolve())
