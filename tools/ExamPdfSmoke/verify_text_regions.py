"""回归验证漏识别文字不会直接作为题图，真实图表保留。全程本地，无模型 API。"""
import importlib.util
from pathlib import Path
import sys
import unittest
import cv2
import numpy as np

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("exam_pdf_import", ROOT / "ClassManager.App/Assets/engine/exam_pdf_import.py")
engine = importlib.util.module_from_spec(spec)
spec.loader.exec_module(engine)
engine.load_modules()
engine.cv2, engine.np = cv2, np
fitz = engine.fitz


class RecoveryTests(unittest.TestCase):
    def setUp(self):
        self.pdf = fitz.open()
        self.page = self.pdf.new_page(width=595, height=842)
        self.text = "A.这是被漏识别的完整题目选项，必须作为可编辑文字保留。"
        self.page.insert_text((60, 80), self.text, fontname="china-s", fontsize=14)
        self.text_box = engine.text_content(self.page)[0][0]
        self.triangle = fitz.Rect(70, 160, 175, 215)
        self.page.draw_polyline([(75, 210), (170, 210), (75, 165), (75, 210)], width=2)
        self.table = fitz.Rect(60, 300, 250, 420)
        self.page.draw_rect(self.table, width=1)
        self.page.draw_line((60, 360), (250, 360), width=1)
        self.page.draw_line((155, 300), (155, 420), width=1)
        self.image, self.scale = engine.raster(self.page)

    def tearDown(self):
        self.pdf.close()

    def test_text_becomes_editable_while_triangle_and_table_survive(self):
        calls = []
        def recognizer(image, **kwargs):
            calls.append(kwargs)
            return [[self.text, .98]], [0]
        rows, pictures = engine.recover_text_regions(self.page, self.image, [],
            [self.text_box, self.triangle, self.table], self.scale, recognizer)
        self.assertEqual([text for _, text in rows], [self.text])
        self.assertEqual(pictures, [self.triangle, self.table])
        self.assertEqual(calls, [{"use_det": False, "use_cls": False}])
        doc = engine.Document()
        engine.output_page(doc, self.page, rows, pictures, None, 1)
        self.assertIn(self.text, [p.text for p in doc.paragraphs])
        self.assertEqual(len(doc.inline_shapes), 2)

    def test_uncertain_or_formula_crop_is_retained(self):
        for text, score in [("正文", .4), ("x+y=2", .99), ("△ABC", .99)]:
            def recognizer(image, **kwargs):
                return [[text, score]], [0]
            rows, pictures = engine.recover_text_regions(self.page, self.image, [],
                [self.text_box], self.scale, recognizer)
            self.assertEqual(rows, [])
            self.assertEqual(pictures, [self.text_box])

    def test_missing_option_prefix_is_recovered_with_the_whole_row(self):
        # 残留框漏掉 A.，先前检测只留下了孤立字母时也应合并成完整选项。
        candidate = fitz.Rect(self.text_box.x0 + 20, self.text_box.y0, self.text_box.x1, self.text_box.y1)
        stem = (fitz.Rect(60, 40, 250, 54), "1.下列说法正确的一项是")
        letter = (fitz.Rect(60, self.text_box.y0, 70, self.text_box.y1), "A.")
        def recognizer(image, **kwargs):
            self.assertGreater(image.shape[1], candidate.width * 3.25)
            return [[self.text, .98]], [0]
        rows, pictures = engine.recover_text_regions(self.page, self.image, [stem, letter],
            [candidate], self.scale, recognizer)
        self.assertEqual(pictures, [])
        self.assertEqual([text for _, text in rows], [stem[1], self.text])

    def test_single_row_keeps_original_crop_including_punctuation_and_markers(self):
        self.assertEqual(engine.text_region_rows(self.page, self.text_box, 12), [self.text_box])

    def test_short_chinese_with_disconnected_strokes_is_still_text(self):
        self.page.insert_text((60, 480), "朋友信之，", fontname="china-s", fontsize=14)
        box = fitz.Rect(58, 465, 132, 485)
        rows, pictures = engine.recover_text_regions(self.page, self.image, [], [box], self.scale,
            lambda *args, **kwargs: ([["朋友信之，", .98]], [0]))
        self.assertEqual([t for _, t in rows], ["朋友信之，"])
        self.assertEqual(pictures, [])

    def test_fragments_rejoin_in_order_but_columns_stay_separate(self):
        rows = [
            (fitz.Rect(60, 60, 70, 74), "A."),
            (fitz.Rect(75, 60, 130, 74), "漏掉的文字"),
            (fitz.Rect(132, 60, 170, 74), "与后半句"),
            (fitz.Rect(180, 60, 240, 74), "另一栏正文"),
        ]
        result = engine.align_scan_rows(rows, 175)
        self.assertEqual([text for _, text in result], ["A. 漏掉的文字与后半句", "另一栏正文"])

    def test_multiline_paragraph_is_split_and_restored_as_editable_text(self):
        for top in (480, 505, 530):
            self.page.insert_text((60, top), "这是多行阅读材料，不能整块误判成插图。", fontname="china-s", fontsize=14)
        box = fitz.Rect(58, 464, 370, 534)
        seen = []
        def recognizer(image, **kwargs):
            seen.append(image.shape)
            return [["这是多行阅读材料，不能整块误判成插图。", .98]], [0]
        rows, pictures = engine.recover_text_regions(self.page, self.image, [], [box], self.scale, recognizer)
        self.assertEqual(len(rows), 3)
        self.assertEqual(pictures, [])
        self.assertEqual(len(seen), 3)

    def test_partial_paragraph_failure_keeps_original_and_reports_region(self):
        for top in (480, 505):
            self.page.insert_text((60, top), "这是需要完整保留的两行阅读材料。", fontname="china-s", fontsize=14)
        box = fitz.Rect(58, 464, 350, 509)
        replies = iter([[["第一行原文", .98]], [["第二行无法确认", .3]]])
        issues = []
        rows, pictures = engine.recover_text_regions(self.page, self.image, [], [box], self.scale,
            lambda *args, **kwargs: (next(replies), [0]), issues)
        self.assertEqual(rows, [])
        self.assertEqual(pictures, [box])
        self.assertEqual(issues[0]["Code"], "unresolved_text_region")
        self.assertEqual(issues[0]["Box"], list(box))

    def test_diagram_with_chinese_labels_and_table_are_not_ocr_text(self):
        self.page.insert_text((76, 190), "面积", fontname="china-s", fontsize=12)
        self.page.insert_text((76, 340), "等级评分", fontname="china-s", fontsize=12)
        def forbidden(*args, **kwargs):
            self.fail("几何图和评分表不应进入文字替换")
        rows, pictures = engine.recover_text_regions(self.page, self.image, [],
            [self.triangle, self.table], self.scale, forbidden)
        self.assertEqual(rows, [])
        self.assertEqual(pictures, [self.triangle, self.table])

    def test_recovery_cannot_erase_an_already_recognized_option_letter(self):
        original = [(fitz.Rect(60, self.text_box.y0, 70, self.text_box.y1), "A.")]
        issues = []
        rows, pictures = engine.recover_text_regions(self.page, self.image, original, [self.text_box],
            self.scale, lambda *args, **kwargs: ([["这是丢失选项字母后的内容", .99]], [0]), issues)
        self.assertEqual(rows, original)
        self.assertEqual(pictures, [self.text_box])
        self.assertTrue(issues)

    def test_multiline_two_column_residue_keeps_each_column_in_reading_order(self):
        anchors = [(fitz.Rect(x, y, x+170, y+12), "已识别的本栏阅读材料正文")
                   for x in (60, 330) for y in (40, 65, 90)]
        for x in (60, 330):
            for y in (480, 505):
                self.page.insert_text((x, y), "这是本栏的阅读材料内容。", fontname="china-s", fontsize=12)
        box = fitz.Rect(58, 465, 560, 510)
        answers = iter(["左栏第一行", "左栏第二行", "右栏第一行", "右栏第二行"])
        def recognizer(image, **kwargs):
            self.assertLess(image.shape[1], box.width * 2)
            return [[next(answers), .98]], [0]
        rows, pictures = engine.recover_text_regions(self.page, self.image, anchors, [box], self.scale, recognizer)
        self.assertEqual(pictures, [])
        self.assertEqual([t for _, t in rows[-4:]], ["左栏第一行", "左栏第二行", "右栏第一行", "右栏第二行"])


if __name__ == "__main__":
    unittest.main()

