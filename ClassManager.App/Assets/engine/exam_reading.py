"""分栏课件的本地 DOCX 入口。复用内置引擎的公式、题型、选项及答案合并规则。"""
import io
import json
import re
import sys
from collections import Counter, defaultdict
from pathlib import Path

# 嵌入版 Python 的 ._pth 默认不包含引擎目录。入口由应用释放到每次任务的独立目录。
sys.path.insert(0, str(Path(sys.executable).resolve().parents[1]))
from docx import Document
from docx.oxml.ns import qn
from docx.text.paragraph import Paragraph
from PIL import Image
from exam2ppt import parser
from exam2ppt.models import AnswerBank, Exam, Group, Question, Section

BLIP = qn("a:blip")
VML_IMAGE = "{urn:schemas-microsoft-com:vml}imagedata"
COMPAT = "{http://schemas.openxmlformats.org/markup-compatibility/2006}AlternateContent"
BREAKS = (qn("w:br"), qn("w:cr"))
CHINESE_NUMBER = re.compile(r"^第\s*([一二三四五六七八九十]{1,3})\s*题(?=[\s.．、:：]|$)")
# 公式的上下标用不可见的私用区字符包裹，字符串规则（题号、选项、答案）照常匹配；
# 生成 PowerPoint 时还原成真正的上下标 run，生成网页时还原成 <sup>/<sub>。
SUP_OPEN, SUP_CLOSE, SUB_OPEN, SUB_CLOSE = "\ue000", "\ue001", "\ue002", "\ue003"


def marked(value):
    """把公式的 Rich 分段写成带标记的普通字符串，保留原始字母而不是 Unicode 上下标。"""
    segs = getattr(value, "segs", None)
    if not segs:
        return str(value)
    out = []
    for chunk, kind in segs:
        if not chunk:
            continue
        if kind == "sup":
            out.append(SUP_OPEN + chunk + SUP_CLOSE)
        elif kind == "sub":
            out.append(SUB_OPEN + chunk + SUB_CLOSE)
        else:
            out.append(chunk)
    return "".join(out)


def paragraphs(path, folder, prefix):
    """按正文顺序读取（包括表格单元格），保留空文字图片段和手动换行。"""
    doc = Document(path)
    saved = {}
    failed = 0
    alternates = set()
    table_types = {}
    for node in doc.element.body.iter(qn("w:p")):
        text = marked(parser.para_text(node, Paragraph(node, doc).text))
        lines = text.split("\n")
        pictures = defaultdict(list)
        line = 0
        for element in node.iter(*BREAKS, BLIP, VML_IMAGE):
            if next(element.iterancestors(qn("w:p")), None) is not node:
                continue  # 嵌套文本框内的段落会单独遍历。
            if element.tag in BREAKS:
                line = min(line + 1, len(lines) - 1)
                continue
            # 同一个 Word 图形的 DrawingML 和 VML 兼容副本只保留一个。
            alternate = next(element.iterancestors(COMPAT), None)
            if alternate in alternates and element.tag == VML_IMAGE:
                continue
            rid = element.get(qn("r:embed" if element.tag == BLIP else "r:id"))
            if not rid or rid not in doc.part.related_parts:
                failed += 1
                continue
            if rid not in saved:
                # rId 只在单份文档内唯一。文件名分别使用原卷 / 答案前缀，不复用全局临时目录。
                data = doc.part.related_parts[rid].blob
                target = folder / f"{prefix}-{len(saved) + 1}.png"
                try:
                    with Image.open(io.BytesIO(data)) as image:
                        # 下载卷中常有 1px 透明对象和近白色占位图，不能挤占阅读区。
                        if max(image.size) <= 100:
                            rgba = image.convert("RGBA")
                            canvas = Image.new("RGB", rgba.size, "white")
                            canvas.paste(rgba, mask=rgba.getchannel("A"))
                            if all(low >= 248 for low, _ in canvas.getextrema()):
                                continue
                        if image.format in ("PNG", "JPEG"):
                            if image.format == "JPEG":
                                target = target.with_suffix(".jpg")
                            if max(image.size) > 100:
                                image.verify()
                            target.write_bytes(data)
                        else:
                            image.convert("RGBA").save(target, "PNG")
                except (OSError, ValueError, SyntaxError, Image.DecompressionBombError):
                    failed += 1
                    continue
                saved[rid] = str(target)
            if alternate is not None:
                alternates.add(alternate)
            pictures[line].append(saved[rid])
        for index, raw in enumerate(lines):
            value = parser._norm(raw)
            if re.fullmatch(r"(?:高[一二三])?(?:语文|英语|数学|物理|化学|生物|政治|历史|地理)第\d+页[（(]共\d+页[）)]", value.replace(" ", "")):
                continue
            if match := CHINESE_NUMBER.match(value):
                value = f"第{parser._cn_to_int(match[1])}题" + value[match.end():]
            # 表格内的诉讼请求、章程等自带“1. ___”编号，不能把它当正卷的另一道题。
            table = next(node.iterancestors(qn("w:tbl")), None)
            if table is not None and prefix == "exam" and value:
                if table not in table_types:
                    cells = ["".join(p.itertext()).strip() for p in table.iter(qn("w:p"))]
                    table_types[table] = any(re.search(r"起诉状|原告[：:]|被告[：:]|诉讼请求", c) for c in cells)
                if table_types[table]:
                    value = "│ " + value
            if value or pictures[index]:
                yield value, pictures[index]
    if failed:
        print(f"有 {failed} 处链接图片或不支持的图片，请检查原文件。", file=sys.stderr)


ANSWER_LABEL = re.compile(r"^(?:[【\[](?:参考)?答案[】\]]|(?:参考)?答案(?=[:：\d])|Answers?\b)\s*[:：]?\s*", re.I)
ANSWER_NUMBER = re.compile(r"(?<!\S)(\d{1,3})\s*(?:[.．](?!\d)|[、:：)）])\s*")
RANGE = re.compile(r"(\d{1,3})\s*[-—–~～至]\s*(\d{1,3})\s*[:：.．]?\s*([A-H\s]+)", re.I)


def answer_rows(rows):
    """兼容横向题号/答案表、英语卷 21–25 ABCDA、答案和解析在同一行。"""
    i = 0
    while i < len(rows):
        text, pictures = rows[i]
        i += 1
        if text.rstrip("：:") == "题号":
            j = i
            while j < len(rows) and re.fullmatch(r"\d{1,3}", rows[j][0]):
                j += 1
            if j > i and j + (j - i) < len(rows) and rows[j][0].rstrip("：:") in ("答案", "参考答案"):
                for number, (answer, images) in zip(rows[i:j], rows[j + 1:]):
                    yield f"{number[0]}. {answer}", images
                i = j + 1 + (j - i)
                continue
        text = re.sub(r"^第\s*(\d{1,3})\s*题\s*[:：]?", r"\1. ", text)
        text = ANSWER_LABEL.sub("【答案】", text)
        text = re.sub(r"^[【\[]第?(\d{1,3})题(?:详解|解析)[】\]]", r"【\1题详解】", text)
        if re.fullmatch(r"(?:【答案】)?(?:\d{1,3}[.．、]\s*[A-H]+\s*){2,}", text):
            text = re.sub(r"(?<=[A-H])(?=\d)", " ", text)
        span = RANGE.fullmatch(text.removeprefix("【答案】"))
        if span:
            letters = "".join(span[3].split()).upper()
            start = int(span[1])
            if len(letters) == int(span[2]) - start + 1:
                text = "【答案】" + " ".join(f"{start + n}. {a}" for n, a in enumerate(letters))
        parts = re.split(r"(?<=[^\s])\s*(?=[【\[](?:解析|详解|\d{1,3}题详解)[】\]])", text)
        for j, part in enumerate(parts):
            yield part.strip(), pictures if j == len(parts) - 1 else []


def annotated_answers(rows):
    """解析版常把整道原题、选项、【答案】和【解析】交替排在一起。仅提取明确标出的答案区。"""
    number = None
    collecting = False
    for text, pictures in rows:
        match = re.match(r"^【(?:参考)?答案】\s*[:：]?\s*(.*)", text)
        if match and number:
            body = match[1]
            repeated = re.match(r"^(\d{1,3})[.．、]\s*(.*)", body)
            if repeated and int(repeated[1]) == number:
                body = repeated[2]
            yield f"【答案】{number}. {body}", pictures
            collecting = True
            continue
        start = question_start(text, set())
        if start and not re.fullmatch(r"[_＿\s]+", start[1]):
            number, collecting = start[0], False
        elif collecting:
            if parser.RE_TOP_SEC.match(text) or parser.RE_SUB_SEC.match(text):
                collecting = False
                number = None
            else:
                yield text, pictures


def publisher_answers(rows):
    """教辅答案的命题透析/思路点拨属于解析，作文评分细则中的 1、2 不再绑定前面的题。"""
    bank, figures = AnswerBank(), defaultdict(list)
    current, mode = None, "answer"
    def add(field, text):
        if current and text:
            field[current] = (field.get(current, "") + "\n" + text).strip()
    for text, images in rows:
        if re.fullmatch(r"[-—–]\s*\d+\s*[-—–]", text):
            continue
        start = re.match(r"^(\d{1,3})[.．、]\s*(?=答案|命题透析|写作提示)(.*)", text)
        if start:
            current, text = int(start[1]), start[2]
        if not current:
            continue
        if text.startswith(("评分细则", "高考作文等级评分标准", "注意事项")):
            mode = "analysis"
        if text.startswith("答案"):
            mode, text = "answer", text[2:].lstrip("：: ")
        elif text.startswith(("命题透析", "思路点拨", "写作提示")):
            mode = "analysis"
        add(bank.answers if mode == "answer" else bank.analyses, text)
        figures[current].extend(images)
    return bank, figures


def read_answers(rows):
    if (any(re.match(r"^\d{1,3}[.．、]\s*命题透析", t) for t, _ in rows) and
            any(re.match(r"^\d{1,3}[.．、]\s*答案", t) for t, _ in rows)):
        return publisher_answers(rows)
    bank = AnswerBank()
    figures = defaultdict(list)
    current = None
    mode = "answer"
    guide = ""

    def add(field, number, value):
        if number and value:
            field[number] = (field.get(number, "") + "\n" + value).strip()

    # 只有在【答案】前出现过原题和选项/问句时才切换模式，避免吞掉纯答案版的首行。
    mixed = False
    has_stem = has_options = False
    for t, _ in rows:
        if re.match(r"^【(?:参考)?答案】", t):
            mixed = has_stem and has_options
            break
        if question_start(t, set()):
            has_stem = True
            has_options = bool(re.search(r"[?？]|[（(]\s*[)）]|[A-D][.．、]", t))
        elif has_stem and re.match(r"^[A-D][.．、]", t):
            has_options = True
    if mixed:
        rows = list(annotated_answers(rows))
    for text, pictures in answer_rows(rows):
        if re.match(r"^(?:[A-H]篇(?:[（(].*)?|七选五(?:[（(].*)?|完形填空|语法填空|(?:第[一二三四]节\s*)?(?:应用文|读后续写).*)$", text):
            current = None
            continue
        if parser.RE_LOOSE_HEAD.match(text) or parser.RE_TOP_SEC.match(text) or parser.RE_SUB_SEC.match(text):
            mode, current = "answer", None
            continue
        if match := parser.RE_GUIDE.match(text):
            mode, guide = "guide", match[1]
            continue
        if match := parser.RE_DETAIL.match(text) or re.match(r"^【(\d{3})题详解】\s*(.*)", text):
            # 详解里的「1. 理由一、2. 理由二」不能改写解析所属的题号。
            mode, current, text = "detail", int(match[1]), match[2]
            if guide:
                bank.guides[current], guide = guide, ""
        elif match := re.match(r"^(?:[【\[](?:解析|详解)[】\]]|解析[:：])\s*(.*)", text):
            mode, text = "analysis", match[1]
        elif match := parser.RE_QNO_ANS.match(text):
            mode, current, text = "answer", int(match[1]), match[2]
        elif match := parser.RE_ANS_HEAD.match(text):
            mode, text = "answer", match[1]
            if text and not ANSWER_NUMBER.match(text):
                current = (max(bank.answers) if bank.answers else 0) + 1
        elif mode == "guide":
            guide = (guide + "\n" + text).strip()
            continue
        # 仅在行首已有题号时拆分集中答案，避免把主观题里的数字当作另一题。
        markers = list(ANSWER_NUMBER.finditer(text)) if mode != "detail" and ANSWER_NUMBER.match(text) else []
        target = bank.answers if mode == "answer" else bank.analyses
        if markers:
            for i, marker in enumerate(markers):
                current = int(marker[1])
                end = markers[i + 1].start() if i + 1 < len(markers) else len(text)
                add(target, current, text[marker.end():end].strip())
        else:
            add(target, current, text)
        if current:
            figures[current].extend(pictures)
    for n, value in list(bank.answers.items()):
        # 英语参考答案常在括号里紧跟中文说明，不该把说明一同填回空格。
        m = re.fullmatch(r"([A-Za-z][ A-Za-z'\-]{0,55})\s*[（(]([^\n]+)[）)]", value)
        if m and re.search(r"[\u3400-\u9fff]", m[2]):
            bank.answers[n] = m[1].strip()
            bank.analyses[n] = (m[2] + "\n" + bank.analyses.get(n, "")).strip()
    return bank, figures


SUBJECT = re.compile(r"^(?:高中|初中|小学|高[一二三]|初[一二三])?(?:语文|英语|数学|物理|化学|生物学?|历史|地理|政治|思想政治|道德与法治|科学|信息技术|English)(?:试题|试卷)?$", re.I)
PASSAGE = re.compile(r"^(?:(?:Passage|Text|Section|Reading(?: Comprehension)?)\s*(?:[A-H]|\d+|[IVX]+)\b|阅读理解[（(]?[一二三四五六\dA-H])", re.I)
DIRECTION = re.compile(r"^(?:请?阅读(?:下面|以下|下列|下文|材料|短文|文章|选文|文本)|(?:请结合|根据)下列材料|(?:请\s*)?Read the following (?:passage|text)|[【\[]?材料[一二三四五六\d:：])", re.I)
NUMBER = re.compile(r"^(?:第\s*(\d{1,3})\s*题\s*[:：.．、]?|Q(?:uestion)?\s*(\d{1,3})\b\s*[:：.．、]?|(\d{1,3})\s*(?:[.．](?=\d{4}年|[^\d]|$)|[、:：)）]))\s*(.*)$", re.I)
WIDTH = str.maketrans("ＡＢＣＤＥＦＧＨ", "ABCDEFGH")


def heading(text):
    if match := PASSAGE.match(text):
        return match[0] if len(text) > 50 or text[match.end():].startswith((":", "：")) else text
    if parser.RE_TOP_SEC.match(text) or parser.RE_SUB_SEC.match(text):
        core = parser._heading_core(text)
        if core:
            return core
    if match := re.match(r"^[（(][一二三四五六七八九十]+[）)]\s*", text):
        if match.end() == len(text) or DIRECTION.match(text[match.end():]):
            return match[0].strip()
    return ""


def question_start(text, known):
    if match := NUMBER.match(text):
        number = int(match[1] or match[2] or match[3])
        if number and not parser.RE_SKIP_Q.match(match[4]):
            return number, match[4]
    # 扫描时题号后的句点可能丢失。此时需答案题号或明确问句佐证。
    if match := re.match(r"^(\d{1,3})\s+(.+)", text):
        if int(match[1]) in known or match[2].endswith(("?", "？")):
            return int(match[1]), match[2]
    return None


def question_text(question, text):
    text = text.translate(WIDTH)
    if re.match(r"^[（(][A-H][）)]", text) or len(re.findall(r"[（(][A-H][）)]", text)) >= 2:
        text = re.sub(r"[（(]([A-H])[）)]", r" \1. ", text).strip()
    if text.startswith("听力说明 "):
        question.extra.append(text.removeprefix("听力说明 "))
    elif start := parser.RE_OPT_START.match(text):
        options, _ = parser._parse_option_chain(text, start[1])
        question.options.extend(options)
    elif text:
        stem, inline = parser._split_stem_options(text)
        if question.options and not inline:
            question.options[-1].text += " " + stem
        else:
            question.extra.append(stem)
        question.options.extend(inline)


def read_exam(rows, bank, figures, default_title):
    section = Section()
    exam = Exam(title=default_title, sections=[section])
    known = bank.qnos() | set(figures)
    rows = list(rows)
    while rows and not rows[0][1] and parser.RE_HEADER_SKIP.search(rows[0][0]):
        rows.pop(0)
    # 无标题的原卷可能从首段正文直接开始；只有可靠的卷头才剥离，保留短材料。
    candidate = (rows and 0 < len(rows[0][0]) <= 80 and not heading(rows[0][0])
                 and not DIRECTION.match(rows[0][0]) and not question_start(rows[0][0], known))
    if candidate and len(rows) >= 2 and SUBJECT.match(rows[1][0].replace(" ", "")):
        exam.title, exam.subtitle = rows[0][0], rows[1][0].replace(" ", "")
        rows = [("", imgs) for _, imgs in rows[:2] if imgs] + rows[2:]
    elif rows and SUBJECT.match(rows[0][0].replace(" ", "")):
        exam.subtitle = rows[0][0].replace(" ", "")
        rows[0] = ("", rows[0][1])
    elif (candidate and not rows[0][0].endswith(tuple("。！？.!?"))
          and re.search(r"试卷|考试|试题|测试|练习卷|\bTest\b", rows[0][0], re.I)):
        exam.title = rows[0][0]
        rows[0] = ("", rows[0][1])

    starts = [question_start(text, known) for text, _ in rows]
    explicit = {start[0] for start in starts if start}
    passages = []

    def new_group():
        entry = Group(), [], []
        section.groups.append(entry[0])
        passages.append(entry)
        return entry

    group, material, positions = new_group()
    question = None
    for (text, images), start in zip(rows, starts):
        title = heading(text)
        if re.fullmatch("[A-H]", text):
            # 独立成行的 A/B 既可能是篇号，也可能是 OCR 单独拆出的选项。
            if question and ord(text) - ord("A") == len(question.options):
                text += "."
            else:
                title = text
        if title or DIRECTION.match(text):
            if question is None and DIRECTION.match(text) and any(
                    "注意事项" in t or "条形码" in t for t in material):
                material.clear()
                group.images.clear()
                positions.clear()
            if question:
                group, material, positions = new_group()
                question = None
            if title:
                group.title = title
                text = text[len(title):].lstrip("：: ")
        if not start and question and not text.startswith("│") and parser._looks_like_orphan_question(text):
            next_number = question.number + 1
            if next_number in known and next_number not in explicit:
                start = next_number, text
        if start:
            question = Question(number=start[0])
            group.questions.append(question)
            text = start[1]
        if question:
            question_text(question, text.removeprefix("│ "))
            if images:
                question.image_after.append((len(question.extra), images))
        else:
            if text:
                material.append(text)
            group.images.extend(images)
            positions.extend([len(material)] * len(images))

    parser.merge(exam, bank)
    counts = Counter(q.number for q in section.questions)
    if any(n > 1 for n in counts.values()):
        print("原卷有重复题号，已保留题目并暂不关联这些题的答案。", file=sys.stderr)
    groups = []
    for g, material, after in passages:
        if not g.questions:
            if g.images or material:
                print("有一组材料未找到题号，请检查原卷。", file=sys.stderr)
            continue
        if re.fullmatch(r"[一二三四五六七八九十]+、(?:单选(?:题)?|选择题|主观题|非选择题|多选题)", g.title or "") and len(material) <= 3 and all(len(t) <= 32 for t in material):
            material = []
        questions = []
        for q in g.questions:
            unique = counts[q.number] == 1
            questions.append(dict(Number=str(q.number), Stem=q.stem_full(),
                                  Options=[f"{o.label}. {o.text}".rstrip() for o in q.options],
                                  Images=q.images, Answer=q.answer if unique else "",
                                  Analysis=q.analysis if unique else "", Guide=q.guide if unique else "",
                                  AnswerImages=figures[q.number] if unique else []))
        groups.append(dict(Title=g.title or "阅读材料", Material=material,
                           Images=g.images, ImageAfter=after, Questions=questions))
    return dict(Title=exam.title, Subject=exam.subtitle, Groups=groups)


def english_sections(rows, bank):
    """分节以原卷为准。题型识别不能依赖答案齐全或固定的高考题号。"""
    rows = list(rows)
    known = set(bank.answers)
    english = sum(bool(re.search(r"[A-Za-z]{3,}\s+[A-Za-z]{2,}", t)) for t, _ in rows) >= 2
    standard = (len(known.intersection(range(21, 66))) >= 35 and english and
                any(re.search(r"第[二三四]部分|七选五|完[形型]填空|语法填空", re.sub(r"\s+", "", t)) for t, _ in rows))
    chunks, chunk = [], []
    kind, area, section = "", "", ""

    def flush():
        if chunk:
            chunks.append((kind, chunk.copy(), section))
            chunk.clear()

    for i, (text, images) in enumerate(rows):
        text = text.translate(WIDTH)
        if standard:
            text = re.sub(r"^([S5][0-9])[.．](?=\s*A)", lambda m: m[1].replace("S","5") + ". ", text)
        mark = re.sub(r"\s+", "", text)
        if re.fullmatch(r"(?:英语)?第?\d{1,2}页[（(]共\d{1,2}页[）)]|扫描全能王创建|装|订|线", mark):
            continue
        part = re.match(r"^第[一二三四五六1-6]部分", mark)
        if part and english:
            flush()
            section = ""
            kind = ""
            if re.search(r"语言(?:知识)?(?:运用|应用)|知识运用|LanguageUse", mark, re.I):
                area, kind, section = "语言运用", "完形填空", "语言运用 · 第一节"
            elif re.search(r"阅读|Reading", mark, re.I):
                area = "阅读"
            elif re.search(r"写作|Writing", mark, re.I):
                area, kind, section = "写作", "应用文", "写作 · 第一节"
            elif re.search(r"听力|Listening", mark, re.I):
                area = "听力"
            else:
                area = ""
        subsection = re.match(r"^第([一二12])节", mark)
        next_kind, next_section = "", section
        head = re.sub(r"^(?:[一二三四五六七八九十]+[、.．]|第[一二12]节)[、:：.．]?", "", mark)
        if re.match(r"七选五|选句填空|选句补全|阅读[七7]选[五5]", head):
            next_kind = "七选五"
        elif re.match(r"完[型形]填空", head):
            next_kind = "完形填空"
        elif re.match(r"语法填空|短文填空|语篇填空", head):
            next_kind = "语法填空"
        elif re.match(r"应用文(?:写作)?|读后续写|书面表达", head):
            next_kind = "读后续写" if "续写" in head else "应用文"
        elif english and subsection and area == "语言运用":
            next_kind = "语法填空" if subsection[1] in ("二", "2") else "完形填空"
        elif english and subsection and area == "阅读" and subsection[1] in ("二", "2"):
            next_kind = "七选五"
        elif english and subsection and area == "写作":
            next_kind = "读后续写" if subsection[1] in ("二", "2") else "应用文"
        # 有些卷子不印题型名或“第×部分”。使用中文作答要求补充分界。
        elif english and re.search(r"从短文后.{0,10}选项中选出|有两项为多余|两项为多余选项", mark):
            next_kind = "七选五"
        elif english and re.search(r"空白处.{0,12}(?:1|一|一个).{0,8}适当.{0,5}单词|括号内单词的正确形式", mark):
            next_kind = "语法填空"
        elif english and re.search(r"选出可以填入空白处|选出可填入空白处", mark):
            next_kind = "完形填空"
        if head in ("阅读理解", "听力"):
            flush()
            kind, section, area = "", "", "听力" if head == "听力" else "阅读"
        if next_kind:
            if area == "语言运用" and next_kind in ("完形填空", "语法填空"):
                next_section = "语言运用 · " + ("第一节" if next_kind == "完形填空" else "第二节")
            if area and subsection:
                n = "二" if subsection[1] in ("二", "2") else "一"
                next_section = f"{area} · 第{n}节"
            if next_kind != kind:
                flush()
                kind = next_kind
            section = next_section
        elif kind and (PASSAGE.match(text) or re.match(
                r"^[一二三四五六七八九十]+、(?:阅读理解|听力|单项选择)", mark)):
            flush()
            kind, section = "", ""
        chunk.append((text, images))
    flush()
    return chunks, standard, english


def blank_group(kind, rows, bank, figures, standard, used, essays):
    material, pictures, positions = [], [], []
    common, choices = [], {}
    active = None
    span = {"七选五": (36, 40), "完形填空": (41, 55), "语法填空": (56, 65)}
    first, last = span.get(kind, (0, 0))
    expected = set(range(first, last + 1)) & set(bank.answers) if standard and first else set()
    numbers = set()
    for text, images in rows:
        option_line = re.match(r"^(\d{1,3})[.．、)）]\s*([AＡ][.．、\s].*)", text)
        if kind == "完形填空" and option_line:
            active, text = int(option_line[1]), option_line[2]
            choices[active] = []
            numbers.add(active)
        if kind == "七选五" and not common and re.match(r"^A[A-Z][a-z]", text):
            text = "A. " + text[1:]
        if kind in ("七选五", "完形填空") and (active is not None or kind == "七选五"):
            if re.match(r"^[A-H][.．、\s]", text):
                dest = common if kind == "七选五" else choices[active]
                dest.extend(re.split(r"(?<=\S)\s+(?=[A-H][.．、]\s*)", text))
                for i, line in enumerate(dest):
                    dest[i] = re.sub(r"^([A-H])[.．、\s]+\s*", r"\1. ", line)
                text = ""
            elif text and (common or active is not None):
                dest = common if common else choices[active]
                if dest:
                    dest[-1] += " " + text
                    text = ""
        if text:
            material.append(text)
        pictures.extend(images)
        positions.extend([len(material)] * len(images))

    def mark(match):
        n = int(match["n"])
        if not n or n in used or (expected and n not in expected):
            return match[0]
        numbers.add(n)
        return f" ___{n}___ "

    if first:
        # 首先从原卷的下划线、语法括号和完形选项中取号，不要求提供答案。
        strong = set(numbers)
        for text in material:
            if re.search(r"小题|满分|词数|部分|适当的单词|每题", text):
                continue
            for pattern in (
                    r"[_＿]+\s*[(（]?\s*([0-9SIlL]{1,3})\s*[)）]?\s*[_＿]*",
                    r"(?<!\d)([0-9SIlL]{1,3})\s*[_＿]+"):
                for token in re.findall(pattern, text):
                    # 单独的 I 是英文单词，SI 则可能是带下划线的 51。
                    if not any(c.isdigit() for c in token) and token not in ("SI", "Sl", "S1"):
                        continue
                    strong.add(int(token.translate(str.maketrans("SIlL", "5111"))))
            if kind == "语法填空":
                for pattern in (r"(?<!\w)[(（](\d{1,3})[)）]",
                                r"(?<!\d)(\d{1,3})[.．]?\s*(?=[(（][A-Za-z])"):
                    strong.update(int(n) for n in re.findall(pattern, text))
        strong = {n for n in strong if n > 0 and n not in used}
        if expected:
            candidates = set(expected)
        else:
            candidates = strong.copy()
            # 相邻的已印空号限定补偿范围，只有原文实际出现的数字才参与，不能凭题量补造。
            if len(strong) >= 3 and max(strong)-min(strong)+1 <= len(strong)+4:
                for text in material:
                    if re.search(r"小题|满分|词数|部分|适当的单词|每题", text):
                        continue
                    for n in re.findall(r"(?<!\d)\d{1,3}(?!\d)", text):
                        if min(strong) <= int(n) <= max(strong):
                            candidates.add(int(n))
        numbers.update(candidates)
        for i, text in enumerate(material):
            if re.search(r"小题|满分|词数|部分|适当的单词|每题", text):
                continue
            def canonical(match):
                token = match["n"]
                n = int(token.translate(str.maketrans("SIlL", "5111")))
                if n not in candidates or n in used:
                    return match[0]
                return f" ___{n}___ "
            # OCR 会把空号粘到英文上，如 48he、sara62，数字边界仍然明确。
            text = re.sub(r"[_＿]*\s*[(（]?(?<!\d)(?P<n>\d{1,3})(?!\d)[)）]?\s*[_＿]*",
                          canonical, text)
            text = re.sub(r"(?<![\w\d])[_＿]*\s*(?P<n>S[0-9IlL]|[1-9][IlL])\s*[_＿]*(?!\w)",
                          canonical, text)
            material[i] = text.strip()
    qs = []
    if first:
        for n in sorted(numbers - used):
            options = common if kind == "七选五" else choices.get(n, [])
            stem = {"七选五":"选择适合填入文中的句子。","完形填空":"选择最恰当的词或短语。","语法填空":"根据上下文填写正确形式。"}[kind]
            if not any(f"___{n}___" in t for t in material):
                print(f"第 {n} 题未定位到原文空格，保留题卡，请核对原页。", file=sys.stderr)
            qs.append(dict(Number=str(n), Stem=stem, Options=list(options), Images=[], Answer=bank.answers.get(n,""),
                           Analysis=bank.analyses.get(n,""), Guide="", AnswerImages=figures.get(n,[])))
    else:
        n = max(used or {0}) + 1
        qs.append(dict(Number=str(n), Stem=kind + " · 请结合题目要求完成写作。", Options=[], Images=[],
                       Answer=essays.get(kind, ""), Analysis="", Guide="", AnswerImages=[]))
    if qs:
        return dict(Title=kind, Kind=kind, Material=material, Images=pictures, ImageAfter=positions, Questions=qs)


def read_paper(rows, answers, title):
    essays = {}
    regular = []
    mode = ""
    for text, pictures in answers:
        if re.match(r"^(?:第[一二]节\s*)?(应用文|读后续写)", text):
            mode = "读后续写" if "续写" in text else "应用文"
        elif mode:
            if not re.fullmatch(r"(?:参考)?范文[:：]?", text):
                essays[mode] = (essays.get(mode, "") + "\n" + text).strip()
        else:
            regular.append((text, pictures))
    bank, figures = read_answers(regular)
    chunks, standard, english = english_sections(rows, bank)
    groups, used = [], set()
    data = dict(Title=title, Subject="", Groups=groups)
    for kind, part, section in chunks:
        if kind:
            entry = blank_group(kind, part, bank, figures, standard, used, essays)
            if entry:
                entry["Section"] = section
                groups.append(entry)
                used.update(int(q["Number"]) for q in entry["Questions"])
                continue
        if english:
            part = clean_scan(part, bank)
        block = read_exam(part, bank, figures, title)
        data.update(Title=block["Title"], Subject=block["Subject"])
        for group in block["Groups"]:
            if english and group["Title"] in ("A", "B", "C", "D"):
                group["Title"] = "阅读理解 " + group["Title"]
            if english and all(int(q["Number"]) <= 20 for q in group["Questions"]) and any("听" in t for t,_ in part):
                group["Title"] = "听力"
            used.update(int(q["Number"]) for q in group["Questions"])
            groups.append(group)
    # OCR 通常一印刷行一段。只在英文卷合并明确的续行，保留题号、段落和图的位置。
    for group in groups:
        if not english:
            continue
        folded, offsets = [], [0]
        for line in group["Material"]:
            if (folded and re.match(r"^[a-z]|^___\d+___", line) and
                    not re.search(r'[.?!。！？]["”]?\s*$', folded[-1]) and
                    re.search(r"[A-Za-z]", folded[-1]) and len(group["Material"]) > 4 and
                    len(offsets)-1 not in group["ImageAfter"]):
                folded[-1] += " " + line
            else:
                folded.append(line)
            offsets.append(len(folded))
        group["ImageAfter"] = [offsets[i] for i in group["ImageAfter"]]
        group["Material"] = folded
    return data


def clean_scan(rows, bank):
    """只校正在选项或参考题号中得到印证的卷面编号。"""
    output = []
    for i, (text, images) in enumerate(rows):
        if re.match(r"^[1-3][.．](?:答卷前|选出每小题|考试结束后)", text):
            continue
        text = re.sub(r"^([0-9ISlL]{2})[.．]?\s*(?=Wh|How|[A-D][.．])",
                      lambda m: m[1].translate(str.maketrans("ISlL", "1511")) + ". ", text)
        text = re.sub(r"^([A-D])\s+(?=[A-Z])", r"\1. ", text)
        if re.match(r"^A[LⅠI]\s+\S", text) and re.search(r"\sB[.．]", text):
            text = "A. " + text[3:]
        if re.match(r"^A[A-Z]", text) and i+1 < len(rows) and re.match(r"^B[.．]",rows[i+1][0]):
            text = "A. " + text[1:]
        if re.match(r"^A[.．].+\sB[.．]", text) and not re.search(r"\sC[.．]",text):
            text = re.sub(r"(?<=\.)\s+(?:C|G)\s+(?=[A-Z])"," C. ",text)
        if re.match(r"^听第.{1,5}段|^听下面|^最佳选项|^有\d+秒钟|^第二节.*15小题",text):
            # 听力过渡语与选择题分开，避免“A、B、C 三个选项”计为额外选项。
            text = "听力说明 " + text
        output.append((text, images))
    return output


def main(exam_path, answer_path, output_path, mode="reading"):
    output = Path(output_path).resolve()
    if mode == "classic":
        from exam2ppt.pipeline import parse_pair
        exam, bank, error = parse_pair(exam_path, answer_path, assets=str(output.parent / "classic-assets"), trust_roles=True)
        if error:
            raise ValueError(error)
        groups = []
        for section in exam.sections:
            for group in section.groups:
                if not group.questions:
                    continue
                groups.append(dict(Title=group.title or section.title, Section=section.title, Kind="",
                    Material=group.material.splitlines(), Images=group.images,
                    Questions=[dict(Number=str(q.number), Stem=q.stem_full(),
                        Options=[f"{o.label}. {o.text}" for o in q.options], Images=q.images,
                        Answer=q.answer, Analysis=q.analysis, Guide=q.guide, AnswerImages=[])
                        for q in group.questions]))
        output.write_text(json.dumps(dict(Title=exam.title, Subject=exam.subtitle, Groups=groups),
                                     ensure_ascii=False), encoding="utf-8")
        return
    answers = list(paragraphs(answer_path, output.parent, "answer")) if answer_path else []
    rows = paragraphs(exam_path, output.parent, "exam")
    data = read_paper(rows, answers, Path(exam_path).stem)
    output.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")


if __name__ == "__main__":
    try:
        main(*sys.argv[1:])
    except Exception as exc:
        print(f"无法解析阅读试卷，请检查原卷和答案是否为可正常打开的 Word 文档。{exc}", file=sys.stderr)
        sys.exit(1)
