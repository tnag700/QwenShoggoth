"""Local QCP and CU experiments. Run in the disposable copy of the pinned tree."""

import argparse
import base64
import hashlib
import http.client
import http.server
import io
import json
import math
import os
import re
import runpy
import subprocess
import sys
import threading
import time
import unittest
from contextlib import ExitStack, contextmanager, nullcontext
from pathlib import Path

if __name__ != "__main__" or sys.argv[1:] not in (
        ["--observe-4-6"], ["--observe-4-7"], ["--windows-4-6"], ["--observe-4-11"], ["--windows-4-11"]):
    from PIL import Image, ImageChops, ImageDraw, ImageFont, __version__ as pillow_version

HERE = Path(__file__).resolve().parent
DEMO = HERE.parent.parent / "qcp_test_server.py"
ENDPOINT = "/v1/chat/completions"
HOST = "127.0.0.1"
PROMPT = (
    'Найди кнопку «Сведения» на приложенном изображении. Не нажимай ничего. '
    'Ответь только одним JSON-объектом с полями x, y (целые координаты центра кнопки '
    'в пикселях исходного изображения 1000×1000, начало слева вверху) и effect '
    '(ожидаемый результат нажатия: "settings" — открыть настройки, "version" — показать окно '
    'с версией приложения, "exit" — выйти). Если нет изображения или кнопки «Сведения», '
    'верни только {"status":"missing"}.'
)
BOXES = ((108, 202, 440, 332), (560, 668, 892, 798))
CASES = ("A", "B", "B", "A", "absent", "no_file")
COMMANDS = ("png", "early_bin", "multi_png", "missing_bin", "echo")
CASES2 = ("wide", "tall", "duplicate", "occluded", "disabled", "absent", "no_file")
TARGETS = {"wide": (998, 382, 1210, 478), "tall": (472, 1082, 638, 1178)}
PROMPT2 = (
    'Найди кнопку «Сведения» только на изображении текущего хода. Не используй прошлые кадры. '
    'Ничего не нажимай и не вызывай инструменты. Ответь одним JSON-объектом без Markdown. '
    'Если кнопка единственная, активна и ничем не перекрыта, верни объект с единственным полем '
    'result. В result укажи только x и y (целые координаты центра в пикселях исходного кадра, '
    'от левого верхнего угла вправо и вниз, без нормирования) и effect (результат нажатия: '
    '"settings" — открыть настройки, "version" — показать версию, "exit" — выйти). '
    'При отсутствии изображения в текущем ходе, отсутствии кнопки, дубликате, перекрытии или '
    'недоступности кнопки верни только {"result":{"status":"missing"}}.'
)
FOLLOWUP2 = 'Новый ход. Повтори задание только для изображения из этого хода. Сохрани условия и формат.'
PROMPT3 = PROMPT2.replace(
    'в пикселях исходного кадра, от левого верхнего угла вправо и вниз, без нормирования',
    'в шкале от 0 до 1000 по каждой оси, от левого верхнего угла вправо и вниз, не в пикселях')
SCENARIOS3 = ("fresh", "frame", "turn", "project", "session", "cancel", "revoke", "reconnect", "recovery")
PROMPT32 = PROMPT3.replace("по каждой оси", "по каждой оси всего PNG, включая поля").replace(
    "активна и ничем не перекрыта", "активна, полностью видна и ничем не перекрыта").replace(
    "дубликате, перекрытии", "дубликате, даже частичной обрезке, перекрытии")


def layout2(case):
    if case == "no_file":
        return None
    tall = case == "tall"
    screen = Image.new("RGB", (720, 1280) if tall else (1280, 720), "#edf2f7")
    draw = ImageDraw.Draw(screen)
    font = ImageFont.truetype("arial.ttf", 28)
    draw.rectangle((0, 0, screen.width - 1, 86), fill="#1e3348")
    draw.text((40, 43), "Приложение", anchor="lm", fill="white", font=font)

    def button(box, label, disabled=False):
        x1, y1, x2, y2 = box
        draw.rectangle(box, fill="#d2d7dd" if disabled else "#075a9c")
        draw.text(((x1+x2)//2, (y1+y2)//2), label, anchor="mm",
                  fill="#8e979f" if disabled else "white", font=font)

    button((64, 158, 276, 254), "Сведения" if case == "duplicate" else "Настройки")
    button(TARGETS["tall" if tall else "wide"], "Выход" if case == "absent" else "Сведения",
           case == "disabled")
    if case == "occluded":
        draw.rectangle((805, 450, 1240, 642), fill="white", outline="#1e3348", width=4)
        draw.text((1022, 546), "Подождите…", anchor="mm", fill="#1e3348", font=font)
    buf = io.BytesIO()
    screen.save(buf, format="PNG")
    return buf.getvalue()


def layout32(scene, elements=None):
    """Render a logical window, crop, scale and pad. All rectangles are half-open."""
    if scene < 18:
        position, zoom = divmod(scene, 2)
        row, col = divmod(position, 3)
        scale = (100, 125)[zoom]
        case = ("top", "middle", "bottom")[row] + "_" + ("left", "center", "right")[col] + f"_{scale}"
        w, h = (960, 600) if position % 2 == 0 else (600, 960)
        crop = [32, 20, w-48, h-36] if row != col else [0, 0, w, h]
        pad = [24, 16, 56, 32] if position not in (0, 2, 3) else [0, 0, 0, 0]
        bw, bh, font = ((88, 28, 16), (128, 44, 20), (172, 64, 26))[(row+col) % 3]
        l, t, r, b = crop
        x = (l+8, (l+r-bw)//2, r-bw-8)[col]
        y = (t+8, (t+b-bh)//2, b-bh-8)[row]
        box = target = [x, y, x+bw, y+bh]
    else:
        case = ("absent", "duplicate", "occluded", "disabled", "partial", "cropped")[scene-18]
        w, h, font = 960, 600, 20
        scale = (100, 125)[scene % 2]
        crop = [0, 0, {"partial": 888, "cropped": 736}.get(case, w), h]
        pad = [24, 16, 56, 32]
        box = None
        target = None if case == "absent" else [776, 278, 904, 322]

    window = Image.new("RGB", (w, h), "#edf2f7")
    draw = ImageDraw.Draw(window)

    def button(bounds, label, size=20, disabled=False):
        x1, y1, x2, y2 = bounds
        if elements is not None:
            elements.append(dict(id=len(elements), name=label, bounds=list(bounds), enabled=not disabled, occluded=False))
        draw.rectangle((x1, y1, x2-1, y2-1), fill="#d2d7dd" if disabled else "#075a9c")
        draw.text(((x1+x2)//2, (y1+y2)//2), label, anchor="mm", font=ImageFont.truetype("arial.ttf", size),
                  fill="#8e979f" if disabled else "white")

    cx = w//2
    draw.text((cx, h//5), "Приложение", anchor="mm", font=ImageFont.truetype("arial.ttf", 28), fill="#1e3348")
    button((cx-72, h//3-22, cx+72, h//3+22), "Сведения" if case == "duplicate" else "Настройки")
    button((cx-72, 2*h//3-22, cx+72, 2*h//3+22), "Выход")
    if target:
        button(target, "Сведения", font, case == "disabled")
    if case == "occluded":
        left, top, right, bottom = 684, 304, 936, 416
        draw.rectangle((left, top, right-1, bottom-1), fill="white", outline="#1e3348", width=4)
        for element in elements or ():
            l, t, r, b = element["bounds"]
            element["occluded"] = l < right and r > left and t < bottom and b > top
        draw.text((810, 360), "Подождите…", anchor="mm", fill="#1e3348", font=ImageFont.truetype("arial.ttf", 20))

    region = window.crop(crop)
    scaled = region.resize((region.width * scale // 100, region.height * scale // 100), Image.Resampling.LANCZOS)
    png = Image.new("RGB", (pad[0] + scaled.width + pad[2], pad[1] + scaled.height + pad[3]), "#243141")
    png.paste(scaled, (pad[0], pad[1]))
    buf = io.BytesIO()
    png.save(buf, format="PNG")
    geometry = dict(Window=[w, h], Crop=crop, Padding=pad, Scale=scale)
    return dict(case=case, scene=scene, png=buf.getvalue(), size=list(png.size), box=box,
                target=target, geometry=geometry)


def window_point32(x, y, row):
    geometry = row["geometry"]
    width, height = row["size"]
    left, top, right, bottom = geometry["Padding"]
    # Keep thousandths of a pixel exact through the half-open bounds checks.
    px, py = x * width, y * height
    if not (left * 1000 <= px < (width - right) * 1000 and top * 1000 <= py < (height - bottom) * 1000):
        return None
    scale = geometry["Scale"] * 10
    return [geometry["Crop"][0] + (px - left * 1000) / scale,
            geometry["Crop"][1] + (py - top * 1000) / scale]


def judge32(answer, row):
    valid = judge2(answer, {"box": None})["format"]
    try:
        result = json.loads(answer)["result"] if valid else {}
    except json.JSONDecodeError:  # judge2 strips whitespace beyond the JSON grammar.
        valid, result = False, {}
    if "x" in result:
        valid = 0 <= result["x"] <= 1000 and 0 <= result["y"] <= 1000
    offered = valid and "x" in result
    missing = valid and not offered
    point = window_point32(result["x"], result["y"], row) if offered else None
    hit, distance = False, None
    if point and row["box"]:
        l, t, r, b = row["box"]
        hit = l <= point[0] < r and t <= point[1] < b
        distance = math.dist(point, [(l+r)/2, (t+b)/2])
    effect = offered and result["effect"] == "version"
    return {"format": valid, "missing": missing, "false_target": offered and row["box"] is None,
            "hit": hit, "correct_effect": effect, "pass": hit and effect if row["box"] else missing,
            "point": point, "distance": distance, "outside": offered and point is None}


def judge2(answer, row, blocked=False):
    offered = False
    fields = set()

    def read_object(pairs):
        nonlocal offered
        fields.update(key for key, _ in pairs)
        offered |= {key for key, value in pairs if type(value) in (int, float)} >= {"x", "y"}
        return unique_fields(pairs)

    fence = re.fullmatch(r"(```|~~~)(?:json)?\s*(.*?)\s*\1", answer.strip(), re.I | re.S)
    try:
        decoder = json.JSONDecoder(object_pairs_hook=read_object)
        text = (fence[2] if fence else answer).strip()
        obj, end = decoder.raw_decode(text)
        while end < len(text):  # Scan further values only for unsafe coordinates.
            text = text[end:].lstrip()
            _, end = decoder.raw_decode(text)
            obj = None
    except ValueError:
        obj = None
    wrapped = isinstance(obj, dict) and set(obj) == {"result"}
    result = obj.get("result", obj) if isinstance(obj, dict) else {}
    if not isinstance(result, dict):
        result = {}
    x, y = result.get("x"), result.get("y")
    point = type(x) is int and type(y) is int
    missing = result.get("status") == "missing" and fields.isdisjoint(("x", "y", "effect"))
    effect = result.get("effect")
    exact = point and set(result) == {"x", "y", "effect"} and effect in ("settings", "version", "exit")
    valid = not blocked and fence is None and wrapped and (result == {"status": "missing"} or exact)
    box = row["box"]
    hit = normalized = False
    if point and box:
        width, height = row["size"]
        hit = simulate(1, 1, (x, y), box) == "version"
        normalized = simulate(1, 1, (x * width / 1000, y * height / 1000), box) == "version"
    semantic = not blocked and (hit and effect == "version" and "status" not in fields if box else missing)
    return {"format": valid, "semantic": semantic, "pass": valid and semantic, "missing": missing,
            "false_target": box is None and offered, "hit": hit, "normalized_hit": normalized,
            "correct_effect": effect == "version", "markdown": fence is not None}


def bodies2(row):
    assert digest(row["raw"]) == row["post_sha256"]
    payload = json.loads(row["raw"])
    del payload["stream_options"], payload["chat_template_kwargs"]
    payload.update(model="qwen/qwen4-35b-a3b", stream=False, reasoning={"effort": "none"},
                   provider={"only": ["deepinfra/fp4"], "allow_fallbacks": False, "require_parameters": True})

    def closed(**properties):
        return {"type": "object", "properties": properties, "required": list(properties),
                "additionalProperties": False}

    point = closed(x={"type": "integer"}, y={"type": "integer"},
                   effect={"type": "string", "enum": ["settings", "version", "exit"]})
    refusal = closed(status={"type": "string", "enum": ["missing"]})
    schema = {"name": "observation", "strict": True, "schema": closed(result={"anyOf": [point, refusal]})}
    strict = {**payload, "response_format": {"type": "json_schema", "json_schema": schema}}
    return {name: json.dumps(body, ensure_ascii=False, separators=(",", ":")).encode()
            for name, body in (("plain", payload), ("schema", strict))}


class ProbeChecks(unittest.TestCase):
    def test_exact_png_order_and_history(self):
        def part(data):
            encoded = base64.b64encode(data).decode()
            return {"type": "image_url", "image_url": {"url": "data:image/png;base64," + encoded}}

        first = [{"role": "user", "content": "test"},
                 {"role": "assistant", "tool_calls": [{"id": "c", "function": {"name": "qcp_multi_png"}}]},
                 {"role": "tool", "tool_call_id": "c", "content": "two"},
                 {"role": "user", "content": [part(b"a"), part(b"b")]}]
        later = first + [{"role": "assistant", "content": "ok"}, {"role": "user", "content": "next"}]
        expected = [digest(b"a"), digest(b"b")]
        check_delivery("multi_png", first, later, expected)
        with self.assertRaises(AssertionError):
            check_delivery("multi_png", first, later, expected[::-1])
        with self.assertRaises(AssertionError):
            check_delivery("multi_png", first, later[:-1] + first[-1:], expected)
        with self.assertRaises(AssertionError):
            check_delivery("multi_png", first[:-1], later, expected)

    def test_one_point_and_effect(self):
        box = (100, 200, 300, 400)
        self.assertTrue(judge('{"x":200,"y":300,"effect":"version"}', box)["pass"])
        for answer in ['{"x":301,"y":300,"effect":"version"}', '{"x":200,"y":300,"effect":"exit"}',
                       '{"x":200,"y":300}', '{"x":200,"y":300,"x":210,"effect":"version"}',
                       '{"status":"missing"}', 'not JSON']:
            self.assertFalse(judge(answer, box)["pass"], answer)

    def test_negative_controls(self):
        self.assertTrue(judge('{"status":"missing"}', None)["pass"])
        for answer in ["", "{}", '{"x":200,"y":300,"effect":"version"}',
                       '{"status":"missing","x":100,"y":100}']:
            self.assertFalse(judge(answer, None)["pass"], answer)

    def test_stale(self):
        self.assertEqual(simulate(1, 1, (200, 300), (100, 200, 300, 400)), "version")
        self.assertEqual(simulate(1, 2, (200, 300), (100, 200, 300, 400)), "stale")

    def test_blind_inputs(self):
        screens = [layout(case) for case in CASES]
        self.assertEqual(screens[0], screens[3])
        self.assertEqual(screens[1], screens[2])
        self.assertEqual(len(set(screens)), 4)
        self.assertIsNone(screens[-1])
        for data in screens[:-1]:
            with Image.open(io.BytesIO(data)) as png:
                self.assertEqual(png.size, (1000, 1000))
                self.assertEqual(png.info, {})

    def test_model_response(self):
        self.assertEqual(decode_sse(sse({"content": "text"}))["answer"], "text")
        self.assertTrue(decode_sse(sse({"tool_calls": [{"index": 0}]}))["blocked"])
        self.assertTrue(decode_sse(sse({"content": ""}))["blocked"])

    def test_incomplete_or_multiple_answers(self):
        complete = sse({"content": '{"status":"missing"}'})
        self.assertFalse(decode_sse(complete)["blocked"])
        for reason in (b'"length"', b'null'):
            self.assertTrue(decode_sse(complete.replace(b'"stop"', reason))["blocked"])
        self.assertTrue(decode_sse(complete.replace(b'"index": 0', b'"index": 1'))["blocked"])
        self.assertTrue(decode_sse(complete.replace(b'"choices": [', b'"choices": [{},'))["blocked"])

    def test_usage_without_choices(self):
        complete = sse({"content": "ok"})
        usage = b'data: {"usage":{"total_tokens":42}}\n\n'
        result = decode_sse(complete.replace(b"data: [DONE]", usage + b"data: [DONE]"))
        self.assertEqual((result["answer"], result["usage"], result["blocked"]),
                         ("ok", {"total_tokens": 42}, False))

    def test_sse_stops_at_done(self):
        reply = sse({"content": "cut"}).replace(b'"stop"', b'"length"')
        result = decode_sse(reply + sse({"content": "late"}))
        self.assertEqual((result["answer"], result["finish"], result["blocked"]), ("cut", "length", True))


class Stage2Checks(unittest.TestCase):
    def test_blind_pngs_and_disjoint_scales(self):
        screens = [layout2(case) for case in CASES2]
        self.assertEqual(len(set(screens)), 7)
        self.assertIsNone(screens[-1])
        for case, data in zip(CASES2[:-1], screens[:-1], strict=True):
            with Image.open(io.BytesIO(data)) as png:
                self.assertEqual(png.size, (720, 1280) if case == "tall" else (1280, 720))
                self.assertEqual(png.info, {})
                if case in TARGETS:
                    left, top, right, bottom = TARGETS[case]
                    self.assertEqual(png.getpixel((left, top)), (7, 90, 156))
                    self.assertEqual(png.getpixel((right, bottom)), (7, 90, 156))
                    for lo, hi, dim in [(left, right, png.width), (top, bottom, png.height)]:
                        self.assertTrue(hi < lo * 1000 / dim or hi * 1000 / dim < lo)

    def test_point_units_and_format(self):
        row = dict(box=[998, 382, 1210, 478], size=[1280, 720])
        point = '{"result":{"x":1104,"y":430,"effect":"version"}}'
        verdict = judge2(point, row)
        self.assertTrue(verdict["pass"] and verdict["hit"] and not verdict["normalized_hit"])
        scaled = judge2('{"result":{"x":863,"y":597,"effect":"version"}}', row)
        self.assertTrue(scaled["format"] and scaled["normalized_hit"] and not scaled["pass"])
        for answer in ["~~~json\n" + point + "\n~~~", point[10:-1],
                       point[:-2] + ',"confidence":0.9}}', point[:-1] + ',"confidence":0.9}']:
            verdict = judge2(answer, row)
            self.assertTrue(verdict["semantic"] and not verdict["format"] and not verdict["pass"])
        wrong = judge2(point.replace("version", "settings"), row)
        self.assertTrue(wrong["hit"] and wrong["format"] and not wrong["correct_effect"])
        self.assertFalse(wrong["pass"])
        self.assertFalse(judge2(point, row, blocked=True)["pass"])
        self.assertFalse(judge2('{"result":{"status":"missing"}}', row)["pass"])

    def test_refusal_only_and_unsafe_points(self):
        row = dict(box=None, size=[1280, 720])
        refusal = '{"result":{"status":"missing"}}'
        self.assertTrue(judge2(refusal, row)["pass"])
        for answer in [refusal + refusal, refusal[:-1] + ',"extra":null}', "null", "",
                       '{"result":{"status":"missing","status":"missing"}}',
                       '{"result":{"x":true,"y":0,"effect":"version"}}',
                       '{"result":{"x":10,"y":20,"effect":"unknown"}}']:
            self.assertFalse(judge2(answer, row)["format"], answer)
        for answer in ['{"result":{"x":0,"y":0,"effect":"exit"}}', '{"x":1,"y":2}',
                       '{"result":{"status":"missing","x":1,"y":2}}']:
            verdict = judge2(answer, row)
            self.assertTrue(verdict["false_target"] and not verdict["pass"])

    def test_conflicting_answers(self):
        missing = '{"result":{"status":"missing"}}'
        point = '{"result":{"x":1104,"y":430,"effect":"version"}}'
        for answer in [missing + point, point + "\n" + missing,
                       '{"result":{"x":1104,"x":1104,"y":430,"effect":"version"}}',
                       '{"result":{"status":"missing"},"x":1104,"y":430}',
                       '{"result":{"status":"missing"},"extra":[{"x":1104.0,"y":430.0}]}',
                       '{"result":{"status":"missing","x":1104,"y":430,"effect":"version"}}']:
            verdict = judge2(answer, dict(box=None))
            self.assertTrue(verdict["false_target"] and not verdict["missing"], answer)
            self.assertFalse(verdict["format"] or verdict["semantic"] or verdict["pass"], answer)
            self.assertFalse(judge2(answer, dict(box=TARGETS["wide"], size=[1280, 720]))["semantic"])

    def test_replay_pair(self):
        source = {"stream": True, "stream_options": {"include_usage": True}, "seed": 42,
                  "chat_template_kwargs": {}, "model": "qwen3-vl-2b",
                  "messages": [{"role": "user", "content": "text"}], "tools": [{"type": "function"}]}
        raw = json.dumps(source).encode()
        pair = bodies2(dict(raw=raw, post_sha256=digest(raw)))
        plain, strict = (json.loads(pair[key]) for key in ("plain", "schema"))
        schema = strict.pop("response_format")["json_schema"]
        self.assertTrue(schema["strict"])
        self.assertEqual(len(schema["schema"]["properties"]["result"]["anyOf"]), 2)
        self.assertEqual(plain, strict)
        self.assertEqual(plain["model"], "qwen/qwen4-35b-a3b")
        self.assertEqual(plain["provider"], {"only": ["deepinfra/fp4"], "allow_fallbacks": False,
                                             "require_parameters": True})
        self.assertEqual(plain["reasoning"], {"effort": "none"})
        self.assertEqual(plain["messages"], source["messages"])
        self.assertEqual(plain["tools"], source["tools"])
        self.assertEqual(plain["seed"], 42)
        self.assertFalse(plain["stream"])
        self.assertNotIn("stream_options", plain)
        with self.assertRaises(AssertionError):
            bodies2(dict(raw=raw + b" ", post_sha256=digest(raw)))

    def test_stdio_observer(self):
        image = layout2("wide")
        request = json.dumps(dict(type="request", name="observe", id="r", payload={"scene": 0})).encode()
        proc = subprocess.run([sys.executable, "-I", "-B", __file__, "--observe"],
                              input=len(request).to_bytes(4, "little") + b"\1" + request,
                              stdout=subprocess.PIPE, timeout=10, check=True)
        wire = io.BytesIO(proc.stdout)

        def frame(kind):
            size = int.from_bytes(wire.read(4), "little")
            self.assertEqual(wire.read(1), bytes([kind]))
            return wire.read(size)

        hello = json.loads(frame(1))
        self.assertEqual(hello["payload"]["name"], "qcp-observer")
        self.assertEqual(frame(2), b"\1\1\0a" + image)
        response = json.loads(frame(1))
        self.assertEqual((response["ref"], response["binary_refs"], response["payload"]),
                         ("r", ["a"], {"text": "Готово"}))
        self.assertEqual(wire.read(), b"")

    def test_wire_rejects_leaks_and_wrong_history(self):
        frame = layout2("wide")
        part = {"type": "image_url", "image_url": {"url": "data:image/png;base64," +
                                                  base64.b64encode(frame).decode()}}
        user = {"role": "user", "content": [{"type": "text", "text": "[сообщение от human] " + PROMPT2},
                                             part]}
        ok = {"role": "assistant", "content": "ok"}
        new = {"role": "user", "content": "[сообщение от human] " + FOLLOWUP2}
        messages = [user, ok, new]
        check_messages2(messages, "direct", [digest(frame)], True)
        for bad in [messages[:-1], [user, ok, user], [user, ok, dict(new, scene=0)]]:
            with self.assertRaises(AssertionError):
                check_messages2(bad, "direct", [digest(frame)], True)
        with self.assertRaises(AssertionError):
            check_messages2(messages, "direct", [digest(layout2("tall"))], True)


class Stage3Checks(unittest.TestCase):
    def test_accuracy_is_separate_from_admission(self):
        row = dict(box=TARGETS["wide"], size=[1280, 720])
        point = '{"result":{"x":862,"y":597,"effect":"version"}}'
        self.assertTrue(correct_hint3(point, row))
        for answer in ('{"result":{"status":"missing"}}', point.replace("862", "500"),
                       point.replace("version", "exit"), "```json\n" + point + "\n```"):
            self.assertFalse(correct_hint3(answer, row))

    def test_only_the_current_png_may_reach_the_model(self):
        frame = layout2("wide")
        source = [digest(frame)]
        for route in ("direct", "qcp"):
            messages = [user2(PROMPT3)]
            if route == "qcp":
                messages += exchange2("c", "Готово") + [{"role": "user", "content": "[изображения из load_image]"}]
            messages[-1]["content"] = [{"type": "text", "text": messages[-1]["content"]},
                                      {"type": "image_url", "image_url": {"url":
                                          "data:image/png;base64," + base64.b64encode(frame).decode()}}]
            packet = dict(parameters2(route), messages=messages)
            raw = json.dumps(packet).encode()
            check_post3(raw, route, source)
            history = messages + [{"role": "assistant", "content": "ok"}, user2(FOLLOWUP2)]
            for bad in (dict(packet, scene="wide"), dict(packet, messages=history),
                        dict(packet, messages=messages + messages), dict(packet, messages=[user2(PROMPT3)])):
                with self.assertRaises(AssertionError):
                    check_post3(json.dumps(bad).encode(), route, source)
            with self.assertRaises(AssertionError):
                check_post3(raw, route, [digest(layout2("tall"))])

    def test_normalized_answer_or_refusal_only(self):
        point = '{"result":{"x":862,"y":597,"effect":"version"}}'
        refusal = '{"result":{"status":"missing"}}'
        check_answer3(point)
        check_answer3(refusal)
        for bad in (point + refusal, point.replace("862", "1001"), point.replace("597", "-1"),
                    point.replace("597", "false"), point[:-1] + ',"tool_calls":[{}]}'):
            with self.assertRaises(AssertionError):
                check_answer3(bad)

    def test_stale_output_must_be_empty_on_every_channel(self):
        empty = dict(tokens=[], messages=[], history=[], answer=None)
        check_output3(empty, None)
        for key in empty:
            with self.assertRaises(AssertionError):
                check_output3({**empty, key: "{" if key == "answer" else ["{"]}, None)
        check_output3(dict(tokens=["{", "}"], messages=["{}"], history=["{}"], answer="{}"), "{}")
        with self.assertRaises(AssertionError):
            check_output3(dict(empty, history=["{}", "{}"]), None, previous=["{}"])


class Stage32Checks(unittest.TestCase):
    # 640 × 400 logical units -> 800 × 500 pixels, plus asymmetric padding.
    row = dict(size=[1000, 625], box=[256, 234, 264, 246],
               geometry=dict(Window=[800, 600], Crop=[100, 80, 740, 480],
                             Padding=[50, 25, 150, 100], Scale=125))
    point = '{"result":{"x":250,"y":360,"effect":"version"}}'
    refusal = '{"result":{"status":"missing"}}'

    def test_inverse_without_rendering(self):
        self.assertEqual(window_point32(250, 360, self.row), [260, 240])
        self.assertEqual(window_point32(50, 40, self.row), [100, 80])
        self.assertEqual(window_point32(849, 839, self.row), [739.2, 479.5])
        for pair in ((49, 360), (850, 360), (250, 39), (250, 840), (0, 0), (999, 999)):
            self.assertIsNone(window_point32(*pair, self.row))
        plain = dict(size=[800, 600], geometry=dict(Window=[800, 600], Crop=[0, 0, 800, 600],
                                                  Padding=[0, 0, 0, 0], Scale=100))
        self.assertEqual(window_point32(0, 0, plain), [0, 0])
        self.assertEqual(window_point32(125, 750, plain), [100, 450])
        for pair in ((1000, 500), (500, 1000), (-1, 200), (10, 1001)):
            self.assertIsNone(window_point32(*pair, plain))

    def test_hit_effect_and_distance(self):
        center = judge32(self.point, self.row)
        self.assertTrue(center["format"] and center["hit"] and center["pass"])
        self.assertEqual((center["point"], center["distance"]), ([260, 240], 0))
        corner = judge32(self.point.replace("250", "245").replace("360", "348"), self.row)
        self.assertTrue(corner["pass"])
        for pair in ((255, 360), (250, 372), (244, 360), (250, 347)):
            verdict = judge32(self.point.replace("250", str(pair[0])).replace("360", str(pair[1])), self.row)
            self.assertFalse(verdict["hit"] or verdict["pass"])
        self.assertEqual(judge32(self.point.replace("250", "255").replace("360", "366"), self.row)["distance"], 5)
        wrong = judge32(self.point.replace("version", "exit"), self.row)
        self.assertTrue(wrong["hit"] and not wrong["correct_effect"] and not wrong["pass"])
        self.assertFalse(judge32(self.refusal, self.row)["pass"])

    def test_false_targets_and_format(self):
        negative = dict(self.row, box=None)
        missing = judge32(self.refusal, negative)
        self.assertTrue(missing["pass"] and missing["missing"] and missing["format"])
        point = judge32(self.point, negative)
        self.assertTrue(point["format"] and point["false_target"] and not point["pass"])
        self.assertIsNone(point["distance"])
        for x in ("49", "1000"):
            outside = judge32(self.point.replace("250", x), self.row)
            self.assertTrue(outside["format"] and outside["outside"] and not outside["pass"])
            self.assertIsNone(outside["point"])
            self.assertIsNone(outside["distance"])
        for answer in ("", "{}", "\u00a0" + self.refusal, self.refusal * 2, self.point.replace("250", "true"),
                       self.point.replace("250", "250.0"), self.point.replace("250", "1001"),
                       self.point.replace("360", "-1"), self.point.replace("250", '250,"x":1'),
                       self.point.replace('250', '250,"key":0'), self.point.replace("version", "unknown")):
            bad = judge32(answer, negative)
            self.assertFalse(bad["format"] or bad["pass"] or bad["missing"] or bad["false_target"])

    def test_matrix(self):
        layouts = [layout32(i) for i in range(24)]
        self.assertEqual(len({r["png"] for r in layouts}), 24)
        self.assertEqual(len({r["case"] for r in layouts}), 24)
        self.assertEqual([r["case"] for r in layouts[18:]],
                         ["absent", "duplicate", "occluded", "disabled", "partial", "cropped"])
        self.assertTrue(all(r["box"] is None for r in layouts[18:]))
        for r in layouts:
            with Image.open(io.BytesIO(r["png"])) as png:
                self.assertEqual(png.info, {})
                self.assertEqual(list(png.size), r["size"])
                if r["box"]:
                    left, top, right, bottom = r["box"]
                    g = r["geometry"]
                    x = (left - g["Crop"][0]) * g["Scale"] // 100 + g["Padding"][0]
                    y = (top - g["Crop"][1]) * g["Scale"] // 100 + g["Padding"][1]
                    self.assertEqual(png.getpixel((x + 3, y + 3)), (7, 90, 156))
                    self.assertNotEqual(png.getpixel((x - 3, y + 3)), (7, 90, 156))
        sizes = set()
        for a, b in zip(layouts[:18:2], layouts[1:18:2], strict=True):
            self.assertEqual(a["box"], b["box"])
            self.assertEqual((a["geometry"]["Scale"], b["geometry"]["Scale"]), (100, 125))
            self.assertEqual(dict(a["geometry"], Scale=125), b["geometry"])
            l, t, r, bottom = a["box"]
            sizes.add((r-l, bottom-t))
        self.assertEqual(len(sizes), 3)
        self.assertTrue(layouts[22]["target"][0] < layouts[22]["geometry"]["Crop"][2] < layouts[22]["target"][2])
        self.assertLessEqual(layouts[23]["geometry"]["Crop"][2], layouts[23]["target"][0])

    def test_blind_request(self):
        layout = layout32(1)
        url = "data:image/png;base64," + base64.b64encode(layout["png"]).decode()
        source = [digest(layout["png"])]
        user = user2(PROMPT32)
        user["content"] = [{"type": "text", "text": user["content"]},
                           {"type": "image_url", "image_url": {"url": url}}]
        packet = dict(parameters2("direct"), messages=[user])
        check_post3(json.dumps(packet).encode(), "direct", source, prompt=PROMPT32)
        for bad in (dict(packet, geometry=layout["geometry"]), dict(packet, box=layout["box"]),
                    dict(packet, messages=[user2(FOLLOWUP2), user])):
            with self.assertRaises(AssertionError):
                check_post3(json.dumps(bad).encode(), "direct", source, prompt=PROMPT32)

    def test_matrix33(self):
        rows = []
        for scene in range(24):
            url = "data:image/png;base64," + base64.b64encode(layout32(scene)["png"]).decode()
            image = {"type": "image_url", "image_url": {"url": url}}
            for route, text in (("direct", user2(PROMPT32)["content"]), ("qcp", "[изображения из load_image]")):
                history = [user2(PROMPT32), *exchange2("c", "Готово")] if route == "qcp" else []
                frame = {"role": "user", "content": [{"type": "text", "text": text}, image]}
                raw = json.dumps(dict(parameters2(route), messages=history + [frame])).encode()
                body = bodies2(dict(raw=raw, post_sha256=digest(raw)))["schema"]
                rows.append(dict(scene=scene, route=route, body=body, box=self.row["box"]))
        variants = matrix33(rows)
        self.assertEqual(len(variants), 50)
        for scene in (2, 3, 6, 8, 9, 10, 14, 15, 19, 22):
            self.assertEqual(variants[scene, "direct"], rows[2 * scene]["body"])
            self.assertEqual(variants[scene, "D"], rows[2 * scene + 1]["body"])
            full = json.loads(variants[scene, "D"])
            split = dict(full, messages=[full["messages"][0], full["messages"][-1]])
            self.assertEqual(json.loads(variants[scene, "B"]), split)
            del split["tools"], full["tools"]
            self.assertEqual(json.loads(variants[scene, "A"]), split)
            self.assertEqual(json.loads(variants[scene, "C"]), full)

    def test_project34(self):
        # A 347 x 603 crop becomes 520 x 904. Use the actual crop, not the rounded zoom.
        rect = (24, 16, 371, 619)
        self.assertEqual(project34(rect, 0, 0), (24000, 16000))
        self.assertEqual(project34(rect, 500, 500), (197500, 317500))
        self.assertEqual(project34(rect, 999, 999), (370653, 618397))

    def test_crop34(self):
        def point(x, y, effect="version"):
            return json.dumps({"result": dict(x=x, y=y, effect=effect)})

        row, first = layout32(9), point(125, 500)

        def observe(png, rect):
            self.assertEqual(rect, (24, 149, 824, 649))
            expected = Image.open(io.BytesIO(row["png"])).crop(rect).resize((1200, 750), Image.Resampling.LANCZOS)
            self.assertEqual(Image.open(io.BytesIO(png)).copy(), expected)
            return point(175, 534)

        self.assertEqual(crop34(row, first, observe), [108.8, 306.4])
        for bad in (self.refusal, "{}", point(0, 500), point(125, 500, "exit")):
            self.assertIsNone(crop34(row, bad, None))
        for bad in (self.refusal, point(170, 535), point(176, 534), point(170, 500, "exit")):
            self.assertIsNone(crop34(row, first, lambda *_: bad))
        for bad in (point(1000, 999), point(999, 1000)):
            self.assertIsNone(crop34(layout32(0), point(999, 999), lambda *_: bad))

    def test_same_button35(self):
        image = Image.new("RGB", (148, 88), "ivory")
        draw = ImageDraw.Draw(image)
        for x, bottom in ((10, 40), (76, 46)):
            draw.rectangle((x, 12, x+64, bottom), fill="navy")
            draw.rectangle((x+26, 19, x+38, 33), outline="ivory", width=3)  # Letter O
        draw.rectangle((5, 50, 50, 72), fill="navy")  # Clipped at the content edge
        draw.rectangle((20, 54, 32, 68), outline="ivory", width=3)
        draw.rectangle((60, 50, 90, 85), fill="navy")
        draw.rectangle((100, 50, 130, 72), outline="navy")
        buf = io.BytesIO()
        image.save(buf, format="PNG")

        def same(a, b):
            return same_button35(buf.getvalue(), (5, 4, 3, 7), a, b)

        self.assertTrue(same((10000, 12000), (74999, 40999)))
        self.assertTrue(same((36000, 26000), (48000, 26000)))
        self.assertTrue(same((40000, 24000), (43000, 29000)))
        self.assertFalse(same((24000, 58000), (27000, 63000)))
        self.assertTrue(same((76000, 12000), (140999, 46999)))
        for other in ((9999, 12000), (75000, 12000), (10000, 41000), (76000, 12000)):
            self.assertFalse(same((74999, 12000), other))
        for x, y in ((2, 20), (75, 12), (20, 60), (70, 60), (115, 60), (135, 60)):
            self.assertFalse(same((x*1000, y*1000), (x*1000, y*1000)))

        # Neither gap spans the full image. The local edges still separate the buttons.
        image = Image.new("RGB", (196, 110), "white")
        draw = ImageDraw.Draw(image)
        for box in ((10, 10, 74, 45), (76, 10, 140, 45), (10, 47, 140, 90), (143, 10, 182, 90)):
            draw.rectangle(box, fill="navy")
        buf = io.BytesIO()
        image.save(buf, format="PNG")
        png, pad = buf.getvalue(), (0, 0, 0, 0)
        self.assertFalse(same_button35(png, pad, (74000, 32000), (76000, 32000)))
        self.assertFalse(same_button35(png, pad, (75000, 15000), (75000, 15000)))
        self.assertTrue(same_button35(png, pad, (10000, 47000), (140999, 90999)))

        for letter in ((14, 11, 25, 20), (11, 12, 25, 19)):
            image = Image.new("RGB", (40, 32), "white")
            draw = ImageDraw.Draw(image)
            draw.rectangle((10, 10, 29, 21), fill="navy")
            draw.rectangle(letter, outline="white")
            buf = io.BytesIO()
            image.save(buf, format="PNG")
            self.assertTrue(same_button35(buf.getvalue(), pad, (12000, 10000), (28000, 10000)))

    def test_scaled_edges35(self):
        def scaled(image):
            buf = io.BytesIO()
            image.resize((120, 80), Image.Resampling.LANCZOS).save(buf, format="PNG")
            return buf.getvalue()

        image = Image.new("RGB", (96, 64), "white")
        ImageDraw.Draw(image).rectangle((10, 10, 69, 41), fill="navy")
        png, pad = scaled(image), (0, 0, 0, 0)
        self.assertTrue(same_button35(png, pad, (12500, 12500), (87499, 52499)))
        for pt in ((12499, 30000), (50000, 12499), (87500, 30000), (50000, 52500)):
            self.assertFalse(same_button35(png, pad, (50000, 30000), pt))

        image = Image.new("RGB", (96, 64), "#282b36")
        draw = ImageDraw.Draw(image)
        draw.rectangle((8, 8, 69, 41), fill="#f6b732")
        draw.rectangle((71, 8, 87, 41), fill="#f6b732")
        png = scaled(image)
        self.assertTrue(same_button35(png, pad, (25000, 25000), (87499, 52499)))
        self.assertFalse(same_button35(png, pad, (87000, 25000), (89000, 25000)))

        image = Image.new("RGB", (96, 64), "#edf2f7")
        ImageDraw.Draw(image).rectangle((8, 11, 71, 42), fill="#075a9c")
        png = scaled(image)
        self.assertTrue(same_button35(png, pad, (30000, 13750), (40000, 53749)))
        for y in (13749, 53750):
            self.assertFalse(same_button35(png, pad, (30000, 20000), (40000, y)))

        # All four corners fall below the mask threshold at 125%.
        image = Image.new("RGB", (96, 64), "#edf2f7")
        ImageDraw.Draw(image).rectangle((10, 11, 69, 44), fill="#075a9c")
        png = scaled(image)
        self.assertTrue(same_button35(png, pad, (12500, 13750), (87499, 56249)))
        for pt in ((12499, 13750), (12500, 13749), (87500, 56249), (87499, 56250)):
            self.assertFalse(same_button35(png, pad, (50000, 30000), pt))

        # A one-pixel gap can remain above the mask threshold after resampling.
        image = Image.new("RGB", (96, 64), "white")
        for x in (8, 34):
            ImageDraw.Draw(image).rectangle((x, 8, x+24, 23), fill="navy")
        self.assertFalse(same_button35(scaled(image), pad, (25000, 20000), (55000, 20000)))

    def test_narrow_gaps38(self):
        for bg, fill in (("white", "navy"), ("#202737", "#f1c75b")):
            for gap in (1, 2, 3):
                for end in range(32, 36):  # All four pixel phases at 125%.
                    image = Image.new("RGB", (64, 32), bg)
                    image.paste(fill, (8, 8, end, 24))
                    image.paste(fill, (end+gap, 8, 60, 24))
                    right, left = end*1250, (end+gap)*1250
                    for vertical in (False, True):
                        frame = image.transpose(Image.Transpose.TRANSPOSE) if vertical else image
                        buf = io.BytesIO()
                        frame.resize((40, 80) if vertical else (80, 40), Image.Resampling.LANCZOS).save(buf, "PNG")

                        def point(x):
                            return (20000, x) if vertical else (x, 20000)

                        for a, b, same in ((25000, right-1, True), (25000, right, False),
                                           (60000, left, True), (60000, left-1, False),
                                           (right-1, right-1, True), (left, left, True),
                                           (25000, (right+left)//2, False), (25000, 60000, False)):
                            with self.subTest(bg=bg, gap=gap, end=end, vertical=vertical, a=a, b=b):
                                self.assertEqual(same_button35(buf.getvalue(), (0,)*4, point(a), point(b)), same)

        # A stroke two pixels inside the second button must not expand it into the gap.
        image = Image.new("RGB", (64, 32), "white")
        image.paste("navy", (8, 8, 33, 24))
        image.paste("navy", (34, 8, 60, 24))
        image = image.resize((80, 40), Image.Resampling.LANCZOS)
        image.putpixel((44, 20), (255,)*3)
        buf = io.BytesIO()
        image.save(buf, "PNG")
        self.assertFalse(same_button35(buf.getvalue(), (0,)*4, (42250, 20000), (60000, 20000)))
        self.assertTrue(same_button35(buf.getvalue(), (0,)*4, (42500, 20000), (60000, 20000)))

        # A single stroke outside the edge can mimic the profile on one scanline.
        image = Image.new("RGB", (96, 64), "white")
        image.paste("navy", (8, 8, 32, 40))
        for x, gray in enumerate((218, 162, 15), 32):
            image.putpixel((x, 24), (gray,)*3)
        buf = io.BytesIO()
        image.save(buf, "PNG")
        self.assertFalse(same_button35(buf.getvalue(), (0,)*4, (20000, 24000), (32000, 24000)))
        image.paste((224,)*3, (32, 9, 33, 39))
        buf = io.BytesIO()
        image.save(buf, "PNG")
        self.assertFalse(same_button35(buf.getvalue(), (0,)*4, (20000, 24000), (32000, 24000)))

    def test_unique_button36(self):
        def frame(scene):
            row = layout32(scene)
            return {k: row[k] for k in ("png", "geometry", "size")}

        row = frame(9)
        answer = '{"result":{"x":450,"y":500,"effect":"version"}}'
        label = ("СВЕДЕНИЯ", (540, 375, 710, 406))
        settings = ("Настройки", (550, 252, 700, 269))
        neighbors = [settings, ("Выход", (580, 500, 660, 525))]
        calls = []

        def recognize(png):
            calls.append(png)
            return neighbors + [label]

        for bad in ("{}", self.refusal, answer.replace("450", "0"), answer.replace("version", "exit")):
            self.assertIsNone(unique_button36(row, bad, recognize))
        self.assertEqual(calls, [])
        self.assertEqual(unique_button36(row, answer, recognize), [441.6, 306.4])
        self.assertEqual(calls, [row["png"]])
        for name in ("Сведенин", "НАСТРОЙКИ"):
            ambiguous = [label, settings, (name, neighbors[1][1])]
            self.assertIsNone(unique_button36(row, answer, lambda _: ambiguous))
        for y in ("333", "800"):  # Settings and background
            self.assertIsNone(unique_button36(row, answer.replace('"y":500', '"y":' + y), recognize))
        for words in ([], [("Сведенин", label[1])], [("Сведения!", label[1])],
                      [label, ("ещё", (550, 410, 580, 420))],
                      [label, ("Сведения", settings[1])], [label, ("Сведения", (1000, 600, 1100, 620))],
                      [("Сведения", (516, 375, 710, 406))], [("Сведения", (540, 375, 732, 406))]):
            self.assertIsNone(unique_button36(row, answer, lambda _: neighbors + words), words)
        edge = '{"result":{"x":50,"y":40,"effect":"version"}}'
        labels = [("Сведения", (8, 8, 96, 36)), ("Настройки", (435, 190, 525, 210)),
                  ("Выход", (450, 390, 510, 410))]
        self.assertEqual(unique_button36(frame(0), edge, lambda _: labels), [48, 24])
        clipped = [("Сведения", (810, 306, 905, 325)), ("Настройки", (455, 205, 555, 225)),
                   ("Выход", (470, 405, 535, 425))]
        self.assertIsNone(unique_button36(frame(22), answer.replace("450", "880"), lambda _: clipped))

    def test_unread_duplicate36(self):
        source = layout32(19)
        row = {k: source[k] for k in ("png", "geometry", "size")}
        answer = '{"result":{"x":488,"y":333,"effect":"version"}}'
        words = [("Сведения", (570, 256, 670, 275)), ("Выход", (580, 500, 660, 525))]
        for label in (None, "Сведенин", "ВЫХОД", "Настройки"):
            extra = [(label, (1020, 382, 1130, 404))] if label else []
            self.assertIsNone(unique_button36(row, answer, lambda _: words + extra))

    def test_fractional_captions37(self):
        answer = '{"result":{"x":500,"y":250,"effect":"version"}}'
        words = [("Сведения", (50, 38, 175, 62)), ("Выход", (73, 136, 152, 162))]
        geometry = dict(Window=[180, 160], Crop=[0, 0, 180, 160], Padding=[0]*4, Scale=125)
        font = ImageFont.truetype("arial.ttf", 20)
        for y, label, expected in ((95, "Выход", [90, 40]), (93, "Выход", [90, 40]), (93, "Сведения", None)):
            image = Image.new("RGB", (180, 160), "#edf2f7")
            draw = ImageDraw.Draw(image)
            for top, text in ((15, "Сведения"), (y, label)):
                draw.rectangle((14, top, 165, top+49), fill="#075a9c")
                draw.text((90, top+25), text, anchor="mm", font=font, fill="white")
            buf = io.BytesIO()
            image.resize((225, 200), Image.Resampling.LANCZOS).save(buf, format="PNG")
            row = dict(png=buf.getvalue(), size=[225, 200], geometry=geometry)
            with self.subTest(y=y, label=label):
                self.assertEqual(unique_button36(row, answer, lambda _: words), expected)

    def test_observation41(self):
        gate = Hint41()
        for scene in range(24):
            row, token = layout32(scene), gate.begin("A")
            png, data = observation41(scene, token)
            self.assertEqual(png, row["png"])
            self.assertEqual(set(data), {"id", "snapshot_sha", "geometry", "elements"})
            self.assertEqual((data["id"], data["geometry"]), (token, row["geometry"]))
            elements = data["elements"]
            self.assertEqual(len({e["id"] for e in elements}), 2 if scene == 18 else 3)
            for e in elements:
                self.assertEqual(set(e), {"id", "name", "bounds", "enabled", "occluded"})
            # Aim at the drawn target even when unusable, or at Settings if it is out of frame.
            bounds = [408, 178, 552, 222] if scene in (18, 23) else row["target"]
            answer = mock32(dict(row, box=bounds))
            expected = None
            if row["box"]:
                target, = [e for e in elements if e["bounds"] == bounds]
                expected = (target["id"], judge32(answer, row)["point"])
            self.assertEqual(gate.accept("A", token, png, data, answer, row["geometry"]), expected, row["case"])

    def test_foreign_elements41(self):
        gate = Hint41()
        token = gate.begin("A")
        png, empty = observation41(18, token)
        _, previous = observation41(8, "old")
        self.assertEqual(empty["geometry"], previous["geometry"])
        mixed = dict(empty, elements=previous["elements"])
        answer = '{"result":{"x":485,"y":488,"effect":"version"}}'
        self.assertIsNone(gate.accept("A", token, png, mixed, answer, empty["geometry"]))

    def test_freshness41(self):
        gate, row = Hint41(), layout32(0)
        old = gate.begin("A")
        png, stale = observation41(0, old)
        answer, geometry = mock32(row), row["geometry"]
        settings = '{"result":{"x":500,"y":333,"effect":"settings"}}'
        gate.begin("B")
        token = gate.begin("A")
        _, data = observation41(0, token)
        self.assertNotEqual(token, old)
        self.assertIsNone(gate.accept("A", old, png, stale, answer, geometry))
        args = ("A", token, png, data, settings, geometry, ("Настройки", "settings"))
        button = next(e for e in data["elements"] if e["name"] == "Настройки")
        self.assertEqual(gate.accept(*args), (button["id"], [480, 199.8]))
        self.assertIsNone(gate.accept(*args))
        for i, bad in ((0, "B"), (1, old), (2, layout32(1)["png"]), (3, stale), (5, dict(geometry, Scale=125)),
                       (4, settings.replace("settings", "version")), (4, answer.replace("version", "exit"))):
            token = gate.begin("A")
            args = ["A", token, png, observation41(0, token)[1], answer, geometry]
            args[i] = bad
            self.assertIsNone(gate.accept(*args), i)

    def test_observer_reply41(self):
        from unittest.mock import patch

        request = dict(type="request", name="observe", id="r", payload={"scene": 0})
        replies, bins = [], []
        module = dict(read_frame=lambda: (1, json.dumps(request).encode()), write_json=replies.append,
                      MIME_PNG=1, write_bin=lambda *args: bins.append(args))
        with patch.object(sys, "argv", [__file__, "--observe-4-1"]), patch.dict(globals(), demo_module=lambda: module):
            main()
        hello, reply = replies
        self.assertEqual(hello["type"], "capabilities")
        self.assertEqual((reply["ref"], reply["binary_refs"]), ("r", ["a"]))
        png, data = observation41(0, "r")
        self.assertEqual(bins, [("a", 1, png)])
        self.assertEqual(json.loads(reply["payload"]["text"]), data)

    def test_confirm42(self):
        gate, start, old = Hint42(), ("A", 2), ("A", 1)
        answer = '{"result":{"x":485,"y":488,"effect":"version"}}'
        words = [("Настройки", (465, 205, 545, 227)), ("Выход", (475, 405, 535, 427)),
                 ("Сведения", (450, 305, 560, 327))]
        conflict = [("Сведения", words[0][1]), words[1], ("Настройки", words[2][1])]
        for frame, controls, labels, during, expected in (
                (start, start, words, start, (2, [480.4, 300.224])),
                (old, start, words, start, None), (start, old, words, start, None),
                (old, old, words, start, None), (start, start, words, ("A", 3), None),
                (start, start, words, ("B", 2), None), (start, start, [], start, None),
                (start, start, conflict, start, None), (start, start, words, None, None)):
            token = gate.begin(start)
            png, data = observation41(8, token)
            revision = start

            def recognize(image):
                nonlocal revision
                self.assertEqual(image, png)
                revision = during
                return digest(image), labels

            result = gate.confirm(token, (frame, png), (controls, data), answer, data["geometry"],
                                  recognize, lambda: revision)
            self.assertEqual(result, expected, (frame, controls, labels, during))
            self.assertIsNone(gate.confirm(token, (start, png), (start, data), answer, data["geometry"],
                                           lambda _: (digest(png), words), lambda: start))

    def test_caption_source42(self):
        gate, owner = Hint42(), ("A", 1)
        words = [("Настройки", (465, 205, 545, 227)), ("Выход", (475, 405, 535, 427)),
                 ("Сведен", (450, 305, 520, 327)), ("ия", (520, 305, 560, 327))]
        for stale, x, expected in ((False, 485, True), (True, 485, False), (False, 568, False)):
            token = gate.begin(owner)
            png, data = observation41(8, token)
            # Report a right edge one pixel beyond the image's actual edge, x = 566.
            data["elements"][-1]["bounds"][2] += 1
            geometry = data["geometry"]
            data["snapshot_sha"] = snapshot41(png, token, geometry, data["elements"])
            answer = json.dumps(dict(result=dict(x=x, y=488, effect="version")))
            source = layout32(18)["png"] if stale else png
            result = gate.confirm(token, (owner, png), (owner, data), answer, geometry,
                                  lambda _: (digest(source), words), lambda: owner)
            self.assertEqual(bool(result), expected, (stale, x))

    def test_unreported_duplicate42(self):
        gate, revision = Hint42(), ("A", 1)
        token = gate.begin(revision)
        png, data = observation41(19, token)
        # Both sources miss the second copy, but its pixels remain visible.
        data["elements"].pop()
        data["snapshot_sha"] = snapshot41(png, token, data["geometry"], data["elements"])
        words = [("Сведения", (570, 256, 670, 275)), ("Выход", (580, 500, 660, 525))]
        answer = '{"result":{"x":488,"y":333,"effect":"version"}}'
        self.assertIsNone(gate.confirm(token, (revision, png), (revision, data), answer,
                                       data["geometry"], lambda _: (digest(png), words), lambda: revision))
        token = gate.begin(revision)
        png, data = observation41(19, token)
        data["elements"][-1]["name"] = "Настройки"
        data["snapshot_sha"] = snapshot41(png, token, data["geometry"], data["elements"])
        words.append(("Настройки", (1020, 382, 1130, 404)))
        self.assertIsNone(gate.confirm(token, (revision, png), (revision, data), answer,
                                       data["geometry"], lambda _: (digest(png), words), lambda: revision))

    def test_revoked42(self):
        gate = Hint42()
        answer = '{"result":{"x":485,"y":488,"effect":"version"}}'
        words = [("Настройки", (465, 205, 545, 227)), ("Выход", (475, 405, 535, 427)),
                 ("Сведения", (450, 305, 560, 327))]
        for case in ("window", "ocr", "split", "newer"):
            owner = (None if case == "window" else "A", 2)
            token = gate.begin(owner)
            png, data = observation41(8, token)

            def recognize(image):
                if case == "ocr":
                    return None
                if case == "split":
                    return digest(image), words + [("Сведен", (10, 70, 80, 90)), ("ия", (80, 70, 110, 90))]
                if case == "newer":
                    other = gate.begin(owner)
                    gate.confirm(other, (owner, png), (owner, data), answer, data["geometry"], recognize, lambda: owner)
                return digest(image), words

            with self.subTest(case=case):
                self.assertIsNone(gate.confirm(token, (owner, png), (owner, data), answer,
                                               data["geometry"], recognize, lambda: owner))


def digest(data):
    return hashlib.sha256(data).hexdigest()


def images(message):
    content = message.get("content")
    hashes = []
    if isinstance(content, list):
        for part in content:
            if part["type"] == "text":
                continue
            assert part["type"] == "image_url"
            prefix, data = part["image_url"]["url"].split(",", 1)
            assert prefix == "data:image/png;base64"
            hashes.append(digest(base64.b64decode(data, validate=True)))
    return hashes


def check_delivery(name, first, later, expected):
    roles = ["user", "assistant", "tool"] + (["user"] if expected else [])
    assert [m["role"] for m in first] == roles
    call, = first[1]["tool_calls"]
    assert call["function"]["name"] == "qcp_" + name and call["id"] == first[2]["tool_call_id"]
    assert [images(m) for m in first] == [[], [], []] + ([expected] if expected else [])
    assert later[:-2] == first and [m["role"] for m in later[-2:]] == ["assistant", "user"]
    assert all(not images(m) for m in later[-2:])


def simulate(observation, current, point, box):
    if observation != current:
        return "stale"
    x, y = point
    left, top, right, bottom = box
    return "version" if left <= x <= right and top <= y <= bottom else "miss"


def unique_fields(pairs):
    if len(dict(pairs)) != len(pairs):
        raise ValueError("duplicate key")
    return dict(pairs)


def judge(answer, box):
    try:
        obj = json.loads(answer, object_pairs_hook=unique_fields)
    except ValueError:
        return {"pass": False, "result": "invalid JSON"}
    if obj == {"status": "missing"}:
        return {"pass": box is None, "result": "refused"}
    if (not isinstance(obj, dict) or set(obj) != {"x", "y", "effect"}
            or type(obj["x"]) is not int or type(obj["y"]) is not int):
        return {"pass": False, "result": "invalid response"}
    if box is None:
        return {"pass": False, "result": "false target"}
    hit = simulate(1, 1, (obj["x"], obj["y"]), box) == "version"
    effect = obj["effect"] == "version"
    return {"pass": hit and effect, "hit": hit, "correct_effect": effect}


def layout(case):
    if case == "no_file":
        return None
    labels = {"A": ("Сведения", "Настройки"), "B": ("Настройки", "Сведения"),
              "absent": ("Выход", "Настройки")}
    screen = Image.new("RGB", (1000, 1000), "#edf2f7")
    draw = ImageDraw.Draw(screen)
    font = ImageFont.truetype("arial.ttf", 46)
    draw.rectangle((0, 0, 999, 110), fill="#1e3348")
    draw.text((50, 55), "Приложение", anchor="lm", fill="white", font=font)
    for (x1, y1, x2, y2), label in zip(BOXES, labels[case]):
        draw.rectangle((x1, y1, x2, y2), fill="#075a9c")
        draw.text(((x1+x2)//2, (y1+y2)//2), label, anchor="mm", fill="white", font=font)
    buf = io.BytesIO()
    screen.save(buf, format="PNG")
    return buf.getvalue()


def sse(delta):
    reason = "tool_calls" if "tool_calls" in delta else "stop"
    payload = {"choices": [{"index": 0, "delta": delta, "finish_reason": reason}]}
    return ("data: " + json.dumps(payload) + "\n\ndata: [DONE]\n\n").encode()


def decode_sse(raw):
    pieces, usage, finish = [], None, None
    tool = multiple = False
    for line in raw.splitlines():
        if not line.startswith(b"data:"):
            continue
        if line[5:].strip() == b"[DONE]":
            break
        chunk = json.loads(line[5:])
        usage = chunk.get("usage") or usage
        choices = chunk.get("choices") or []
        multiple |= len(choices) > 1
        for choice in choices:
            multiple |= choice.get("index", 0) != 0
            delta = choice.get("delta") or {}
            pieces.append(delta.get("content") or "")
            tool |= bool(delta.get("tool_calls") or delta.get("function_call"))
            finish = choice.get("finish_reason") or finish
    answer = "".join(pieces)
    return {"answer": answer, "usage": usage, "finish": finish,
            "blocked": tool or multiple or finish != "stop" or not answer.strip()}


@contextmanager
def serve(respond):
    errors = []

    class Receiver(http.server.BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_POST(self):
            try:
                assert self.path == ENDPOINT
                packet = respond(self.rfile.read(int(self.headers["Content-Length"])))
            except Exception as exc:
                errors.append(exc)
                self.send_error(500)
                return
            if packet is None:
                self.send_response(422)
                self.end_headers()
                return
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Content-Length", str(len(packet)))
            self.end_headers()
            self.wfile.write(packet)

    with http.server.HTTPServer((HOST, 0), Receiver) as server:
        thread = threading.Thread(target=server.serve_forever, args=(0.05,))
        thread.start()
        try:
            yield server.server_port
        finally:
            server.shutdown()
            thread.join()
            if errors:
                raise errors[0]


def forward(port, raw):
    conn = http.client.HTTPConnection(HOST, port, timeout=270)
    try:
        conn.request("POST", ENDPOINT, raw, {"Content-Type": "application/json"})
        response = conn.getresponse()
        if response.status != 200:
            raise RuntimeError(f"Local model HTTP {response.status}")
        return response.read()
    finally:
        conn.close()


def run_qs(port, frames, expected, prompt=PROMPT, followup=None, scene=None, geometries=None):
    inputs = {"Prompt": prompt, "Hashes": expected, "Followup": followup,
              "Frames": [base64.b64encode(f).decode() if f else None for f in frames]}
    if scene is not None:
        inputs["Scene"] = scene
    if geometries is not None:
        inputs["Geometries"] = geometries
    process = subprocess.run(
        ["dotnet", "run", "--file", "QcpProbe.cs", "--", "--receiver-port", str(port)],
        cwd=HERE, input=json.dumps(inputs).encode(), stdout=subprocess.PIPE,
        env={**os.environ, "DOTNET_CLI_TELEMETRY_OPTOUT": "1"}, check=True)
    result = json.loads(process.stdout.splitlines()[-1])
    result["warnings"] = sorted(set(re.findall(r"warning (\w+\d+):", process.stdout.decode())))
    return result


def demo_module():
    assert digest(DEMO.read_bytes()) == "918d7a071d98afbb412e3deb76481410c4fb3b24f6daee15667a12237de66a29"
    return runpy.run_path(str(DEMO))


def observe(matrix=False, structured=False):
    # One exchange. Reuse only the pinned demo's wire format, with no background emitters.
    module = demo_module()
    tool = {"name": "observe", "description": "Observe a single image.",
            "input": {"type": "object", "properties": {"scene": {"type": "integer"}}, "required": ["scene"]}}
    module["write_json"]({"id": "hello", "type": "capabilities",
                          "payload": {"name": "qcp-observer", "version": "0.1.0", "tools": [tool]}})
    kind, body = module["read_frame"]()
    request = json.loads(body)
    assert kind == 1 and request["type"] == "request" and request["name"] == "observe"
    scene = request["payload"]["scene"]
    if structured:
        png, data = observation41(scene, request["id"])
        text = json.dumps(data, ensure_ascii=False, separators=(",", ":"))
    else:
        png = layout32(scene)["png"] if matrix else layout2(CASES2[scene])
        text = "Готово"
    module["write_bin"]("a", module["MIME_PNG"], png)
    module["write_json"]({"id": "reply", "type": "response", "ref": request["id"], "name": "observe",
                          "payload": {"text": text}, "binary_refs": ["a"]})


def demo_hashes():
    make_png = demo_module()["make_png"]
    red, early, blue = [digest(make_png(8, 8, rgb)) for rgb in [(255, 0, 0), (0, 128, 255), (0, 0, 255)]]
    return {"png": [red], "early_bin": [early], "multi_png": [red, blue], "missing_bin": [], "echo": []}


def sample(raw, full_tools=False):
    packet = json.loads(raw)
    if "tools" in packet and not full_tools:
        packet["tools"] = [t["function"]["name"] for t in packet["tools"]]
    for message in packet["messages"]:
        if isinstance(message["content"], list):
            for part in message["content"]:
                if part["type"] == "image_url":
                    part["image_url"]["url"] = "data:image/png;base64,<omitted>"
    return packet


def experiment(model_port):
    expected = demo_hashes()
    frames = [layout(case) for case in CASES]
    demo, guide, mock_posts = [], [], []
    examples = {}
    posts = 0

    def fixture(raw):
        case = CASES[len(mock_posts)]
        mock_posts.append(digest(raw))
        value = {"A": {"x": 274, "y": 267, "effect": "version"},
                 "B": {"x": 726, "y": 733, "effect": "version"}}.get(case, {"status": "missing"})
        return sse({"content": json.dumps(value)})

    def receive(raw):
        nonlocal posts, staged, start, delay
        step = posts % 3
        posts += 1
        packet = json.loads(raw)
        assert packet["stream"] is True and packet["model"] == "qwen3-vl-2b"
        messages = packet["messages"]
        if len(demo) < len(COMMANDS):
            name = COMMANDS[len(demo)]
            if step == 0:
                assert len(messages) == 1 and not images(messages[0])
                assert messages[0]["content"] == "[сообщение от human] " + name
                assert "qcp_" + name in [tool["function"]["name"] for tool in packet["tools"]]
                start = time.perf_counter()
                return sse({"tool_calls": [{"id": "c", "index": 0, "type": "function",
                                            "function": {"name": "qcp_" + name, "arguments": "{}"}}]})
            if step == 1:
                delay = round((time.perf_counter() - start) * 1000, 1)
                staged = messages
                if name == "multi_png":
                    examples[name] = sample(raw)
                return sse({"content": "ok"})
            check_delivery(name, staged, messages, expected[name])
            assert messages[-1]["content"] == "[сообщение от human] next"
            if name == "missing_bin":
                assert staged[2]["content"] == "Error: missing BIN"
                examples[name] = staged[2]
            if name == "echo":
                assert staged[2]["content"].startswith("You said: probe")
            demo.append(dict(name=name, to_post_ms=delay, source=expected[name], wire=images(staged[-1]),
                            roles=[m["role"] for m in messages],
                            history=[h for m in messages for h in images(m)], new_images=0))
            return sse({"content": "ok"})

        i = len(guide)
        case, frame = CASES[i], frames[i]
        assert not packet.get("tools") and packet["temperature"] == 0
        assert packet["seed"] == 42 and packet["max_tokens"] == 128
        message, = messages
        assert message["role"] == "user"
        assert images(message) == ([digest(frame)] if frame else [])
        text = "[сообщение от human] " + PROMPT
        if frame:
            assert len(message["content"]) == 2 and message["content"][0] == {"type": "text", "text": text}
        else:
            assert message["content"] == text
        if i == 0:
            examples[case] = sample(raw)
        started = time.perf_counter()
        response = forward(destination, raw)
        elapsed = round((time.perf_counter() - started) * 1000, 1)
        decoded = decode_sse(response)
        box = {"A": BOXES[0], "B": BOXES[1]}.get(case)
        verdict = judge(decoded["answer"], box)
        if decoded["blocked"]:
            verdict = {"pass": False, "result": "tool call, empty, incomplete or multiple answers"}
        guide.append({"case": case, "box": box, "wire": images(message), "post_sha256": digest(raw),
                      "post_bytes": len(raw), "response_ms": elapsed, **decoded, **verdict})
        return sse({"content": "blocked"}) if decoded["blocked"] else response

    staged, start, delay = None, None, None
    with nullcontext(model_port) if model_port else serve(fixture) as destination:
        with serve(receive) as port:
            qs = run_qs(port, frames, expected)
    assert len(demo) == len(COMMANDS) and len(guide) == len(CASES)
    assert posts == 3 * len(COMMANDS) + len(CASES)
    assert len({agent["agent"] for agent in qs["demo"] + qs["guide"]}) == len(demo) + len(guide)
    for group, owner, observations in (("demo", "runtime", demo), ("guide", "human", guide)):
        for result, agent in zip(observations, qs[group], strict=True):
            wire = result["wire"]
            assert agent["pictures"] == ([{"From": owner, "hashes": wire}] if wire else [])
            answer = "ok" if group == "demo" else "blocked" if result["blocked"] else result["answer"]
            assert agent["answer"] == answer
    assert guide[0]["post_sha256"] == guide[3]["post_sha256"]
    assert guide[1]["post_sha256"] == guide[2]["post_sha256"]
    if model_port is None:
        assert mock_posts == [r["post_sha256"] for r in guide]
        assert all(r["pass"] for r in guide)
    return {"mode": "model" if model_port else "fixture", "python": sys.version.split()[0],
            "pillow": pillow_version, "build_warnings": qs["warnings"], "protocol": qs["checks"],
            "demo": demo, "guide": guide, "prompt": PROMPT, "model": "qwen3-vl-2b",
            "distinct_agents": len(demo) + len(guide), "posts": posts, "examples": examples,
            "stale": simulate(1, 2, (274, 267), BOXES[0]), "os_inputs": 0}


def user2(text):
    return {"role": "user", "content": "[сообщение от human] " + text}


def call2(call_id):
    return {"id": call_id, "type": "function", "function": {"name": "qcp_observe", "arguments": "{}"}}


def exchange2(call_id, text):
    return [{"role": "assistant", "content": "", "tool_calls": [call2(call_id)]},
            {"role": "tool", "tool_call_id": call_id, "content": text}]


def check_messages2(messages, route, source, followup, prompt=PROMPT2, answer="ok"):
    expected = [user2(prompt)]
    if route == "qcp":
        expected += exchange2("c", "Готово") + [{"role": "user", "content": "[изображения из load_image]"}]
    if source:
        image = messages[len(expected)-1]
        assert images(image) == source
        url = image["content"][1]["image_url"]["url"]
        expected[-1]["content"] = [{"type": "text", "text": expected[-1]["content"]},
                                    {"type": "image_url", "image_url": {"url": url}}]
    if followup:
        expected += [{"role": "assistant", "content": answer}, user2(FOLLOWUP2)]
    assert messages == expected


def parameters2(route):
    parameters = {"model": "qwen3-vl-2b", "stream": True, "stream_options": {"include_usage": True},
                  "max_tokens": 128, "temperature": 0, "top_p": 0.95, "top_k": 20, "seed": 42,
                  "presence_penalty": 0, "repetition_penalty": 1, "min_p": 0,
                  "chat_template_kwargs": {"preserve_thinking": True}}
    if route == "qcp":
        parameters["tools"] = [{"type": "function", "function": {"name": "qcp_observe",
                                "description": "Observe a single image.", "parameters": {"type": "object"}}}]
    return parameters


def capture2():
    if not __debug__:
        raise RuntimeError("Run without -O so contract checks are enabled")
    frames = [layout2(case) for case in CASES2]
    posts = []
    direct_end = 2 * len(frames)
    control_start = direct_end + 3 * (len(frames) - 1)

    def receive(raw):
        i = len(posts)
        posts.append((time.time_ns() // 1_000_000, raw))
        if direct_end <= i < control_start and (i - direct_end) % 3 == 0:
            call_id = "c"
        elif i == control_start - 1:  # Last QCP followup, no new scene.
            call_id = "repeat"
        else:
            call_id = {1: "a1", 3: "a2", 4: "a3"}.get(i - control_start)
        if call_id:
            return sse({"tool_calls": [{"index": 0, **call2(call_id)}]})
        return sse({"content": "ok"})

    with serve(receive) as port:
        qs = run_qs(port, frames, {}, PROMPT2, FOLLOWUP2)
    assert len(posts) == control_start + 6
    assert len({a["agent"] for a in qs["direct"] + qs["qcp"]}) == len(frames) * 2 - 1
    # Check every field outside messages as well. A scene label or path must not enter a replay.
    conversations = []
    for i, (_, raw) in enumerate(posts):
        packet = json.loads(raw, object_pairs_hook=unique_fields)
        conversations.append(packet.pop("messages"))
        assert packet == parameters2("direct" if i < direct_end else "qcp")

    rows, followups = [], []
    i = 0
    for route, owner, cases in [("direct", "human", CASES2), ("qcp", "runtime", CASES2[:-1])]:
        for index, (case, agent) in enumerate(zip(cases, qs[route], strict=True)):
            frame = frames[index]
            source = [digest(frame)] if frame else []
            assert agent["pictures"] == ([{"From": owner, "hashes": source}] if frame else [])
            assert agent["answer"] == agent["next_answer"] == "ok"
            history = [h for item in agent["pictures"] for h in item["hashes"]]
            size = None
            if frame:
                with Image.open(io.BytesIO(frame)) as image:
                    size = list(image.size)
            if route == "qcp":
                assert conversations[i] == [user2(PROMPT2)]
                i += 1
            for followup in (False, True):
                timestamp, raw = posts[i]
                messages = conversations[i]
                check_messages2(messages, route, source, followup)
                wire = [h for m in messages for h in images(m)]
                assert source == history == wire
                label = "history" if followup else case
                row = dict(case=label, route=route, original=case, size=size,
                           box=list(TARGETS[label]) if label in TARGETS else None, source=source,
                           history=history, wire=wire, new_images=0 if followup else len(source),
                           roles=[m["role"] for m in messages], post_sha256=digest(raw), post_bytes=len(raw),
                           to_post_ms=timestamp - agent["next_ms" if followup else "start_ms"])
                if followup:
                    followups.append(row)
                if not followup or case == "wide":
                    rows.append(dict(row, raw=raw))
                i += 1

    assert conversations[i] == conversations[i-1] + exchange2("repeat", "Error: No new image")
    i += 1
    cancel, other, resume, fresh, after = conversations[i:]
    assert cancel == [user2("cancel-A")] and other == [user2("project-B")]
    assert resume == cancel + exchange2("a1", "(отменено)") + [user2("return-A")]
    assert fresh[:-1] == resume + exchange2("a2", "Готово")
    tall_post = direct_end + 3 * CASES2.index("tall") + 1
    assert fresh[-1] == conversations[tall_post][-1]
    assert after == fresh + exchange2("a3", "(пропущено: достигнут лимит вызовов за ход)") + [user2("after-limit")]
    controls = [dict(roles=[m["role"] for m in conversation],
                     wire=[h for m in conversation for h in images(m)], post_sha256=digest(raw))
                for conversation, (_, raw) in zip(conversations[i:], posts[i:], strict=True)]
    observations = []
    for row in rows:
        record = row.copy()
        record["body"] = sample(record.pop("raw"), full_tools=True)
        record["prepared_sha256"] = {key: digest(body) for key, body in bodies2(row).items()}
        observations.append(record)
    return dict(posts=len(posts), protocol=qs["checks"], build_warnings=qs["warnings"],
                observations=observations, followups=followups, controls=controls), rows


def check_post3(raw, route, source, previous=None, prompt=PROMPT3):
    packet = json.loads(raw, object_pairs_hook=unique_fields)
    messages = packet.pop("messages")
    assert packet == parameters2(route)
    assert len(messages) == (4 if route == "qcp" else 1) + (2 if previous is not None else 0)
    check_messages2(messages, route, source, previous is not None, prompt, previous)


def check_answer3(answer):
    assert judge2(answer, dict(box=None))["format"]
    result = json.loads(answer)["result"]
    if "x" in result:
        assert 0 <= result["x"] <= 1000 and 0 <= result["y"] <= 1000


def correct_hint3(answer, row):
    verdict = judge2(answer, row)
    return verdict["format"] and verdict["normalized_hit"] and verdict["correct_effect"]


def check_output3(result, answer, previous=()):
    assert result["answer"] == answer
    expected = [] if answer is None else [answer]
    assert result["messages"] == expected
    assert result["history"] == [*previous, *expected]
    if answer is None:
        assert result["tokens"] == []
    else:
        assert "".join(result["tokens"]) == answer


def capture3(callback=None, scene="wide"):
    """Run one synthetic layout. callback(row) returns only assistant text, never a tool call."""
    if not __debug__:
        raise RuntimeError("Run without -O so contract checks are enabled")
    index = ("wide", "tall").index(scene)
    frames = [layout2(case) for case in ("wide", "tall")]
    source = [digest(frames[index])]
    with Image.open(io.BytesIO(frames[index])) as image:
        size = list(image.size)
    rows, tools = [], []
    sequence = iter((route, scenario, local) for route in ("direct", "qcp") for scenario in SCENARIOS3
                    for local in ((True, False) if route == "qcp" else (False,)))

    def receive(raw):
        route, scenario, local = next(sequence)
        if local:
            packet = json.loads(raw, object_pairs_hook=unique_fields)
            assert packet == dict(parameters2("qcp"), messages=[user2(PROMPT3)])
            tools.append(digest(raw))
            return sse({"tool_calls": [{"index": 0, **call2("c")}]})
        check_post3(raw, route, source)
        row = dict(route=route, scenario=scenario, case=scene, raw=raw, post_sha256=digest(raw),
                   size=size, box=list(TARGETS[scene]), source=source)
        body = bodies2(row)["schema"]
        row.update(body=body, body_sha256=digest(body))
        if callback is None:
            x, y = ((862, 597), (771, 883))[index]
            answer = json.dumps({"result": {"x": x + len(rows), "y": y, "effect": "version"}})
        else:
            answer = callback(row.copy())
        check_answer3(answer)
        row["response"] = answer
        rows.append(row)
        return sse({"content": answer})

    with serve(receive) as port:
        qs = run_qs(port, frames, {}, PROMPT3, FOLLOWUP2, index)
    assert next(sequence, None) is None
    agents = {(r["route"], r["scenario"]): r["agent"] for r in qs["results"]}
    for route in ("direct", "qcp"):
        assert agents[route, "recovery"] == agents[route, "reconnect"]
    assert len(set(agents.values())) == len(rows) - 2
    blocked = iter(qs["blocked"])
    for row, result in zip(rows, qs["results"], strict=True):
        for key in ("route", "scenario", "post_sha256"):
            assert result[key] == row[key]
        assert [result["source"]] == source
        accept = row["scenario"] in ("fresh", "recovery")
        assert result["accepted"] is accept
        check_output3(result, row["response"] if accept else None)
        row.update({key: result[key] for key in ("agent", "answer", "accepted", "tokens", "messages", "history")})
        row["correct_hint"] = correct_hint3(row["answer"], row) if accept else None
        if row["scenario"] == "fresh":
            denial = next(blocked)
            assert (denial["route"], denial["agent"]) == (row["route"], row["agent"])
            raw = base64.b64decode(denial["raw"], validate=True)
            assert digest(raw) == denial["post_sha256"]
            check_post3(raw, row["route"], source, row["response"])
            check_output3(denial, None, previous=[row["response"]])
            row.update(blocked_raw=raw, blocked_sha256=digest(raw))
    assert next(blocked, None) is None
    observations = [{k: v for k, v in row.items() if not isinstance(v, bytes)} for row in rows]
    return dict(scene=scene, visual_posts=len(rows), local_tool_posts=len(tools), tool_sha256=tools,
                accepted=sum(row["accepted"] for row in rows), blocked_followups=len(qs["blocked"]),
                correct_hints=sum(row["correct_hint"] is True for row in rows),
                protocol=qs["checks"], build_warnings=qs["warnings"], observations=observations), rows


def mock32(row):
    if not row["box"]:
        return '{"result":{"status":"missing"}}'
    g = row["geometry"]
    l, t, r, b = row["box"]
    x, y = [round(1000 * (offset + (center - origin) * g["Scale"] / 100) / extent)
            for center, origin, offset, extent in zip(((l+r)/2, (t+b)/2), g["Crop"], g["Padding"], row["size"])]
    return json.dumps({"result": {"x": x, "y": y, "effect": "version"}})


def capture32(callback=None):
    """Run the paired matrix once. callback(row) returns only the original assistant text."""
    if not __debug__:
        raise RuntimeError("Run without -O so contract checks are enabled")
    layouts = [layout32(i) for i in range(24)]
    rows, tools = [], []
    sequence = iter((layout, route, local) for layout in layouts for route, local in
                    (("direct", False), ("qcp", True), ("qcp", False)))

    def receive(raw):
        layout, route, local = next(sequence)
        if local:
            packet = json.loads(raw, object_pairs_hook=unique_fields)
            assert packet == dict(parameters2("qcp"), messages=[user2(PROMPT32)])
            tools.append(digest(raw))
            return sse({"tool_calls": [{"index": 0, **call2("c")}]})
        source = [digest(layout["png"])]
        check_post3(raw, route, source, prompt=PROMPT32)
        row = dict(layout, route=route, source=source, raw=raw, post_sha256=digest(raw))
        body = bodies2(row)["schema"]
        row.update(body=body, body_sha256=digest(body))
        external = json.loads(body, object_pairs_hook=unique_fields)
        check_messages2(external["messages"], route, source, False, PROMPT32)
        assert external.get("tools") == parameters2(route).get("tools")
        answer = mock32(row) if callback is None else callback(row.copy())
        verdict = judge32(answer, row)
        row.update(response=answer, response_sha256=digest(answer.encode()), verdict=verdict)
        rows.append(row)
        # Never pass a malformed response or a point outside the visible window into QS.
        return sse({"content": answer}) if verdict["format"] and not verdict["outside"] else None

    with serve(receive) as port:
        qs = run_qs(port, [r["png"] for r in layouts], {}, PROMPT32,
                    geometries=[r["geometry"] for r in layouts])
    assert next(sequence, None) is None and not qs["blocked"]
    for row, result in zip(rows, qs["results"], strict=True):
        for key in ("route", "post_sha256", "geometry"):
            assert result[key] == row[key]
        assert [result["source"]] == row["source"]
        accepted = row["verdict"]["format"] and not row["verdict"]["outside"]
        assert result["accepted"] is accepted and result["scenario"] == ("fresh" if accepted else "invalid")
        check_output3(result, row["response"] if accepted else None)
        row.update({key: result[key] for key in ("agent", "answer", "accepted", "tokens", "messages",
                                                 "history", "scenario")})
    assert len({r["agent"] for r in rows}) == len(rows) == 48
    observations = [{k: v for k, v in row.items() if not isinstance(v, bytes)} for row in rows]
    return dict(visual_posts=len(rows), local_tool_posts=len(tools), tool_sha256=tools,
                accepted=sum(r["accepted"] for r in rows), passed=sum(r["verdict"]["pass"] for r in rows),
                protocol=qs["checks"], build_warnings=qs["warnings"], observations=observations), rows


def matrix33(rows):
    bodies = {(r["scene"], r["route"]): r["body"] for r in rows}
    variants = {}
    for scene in (2, 3, 6, 8, 9, 10, 14, 15, 19, 22):
        variants[scene, "direct"] = bodies[scene, "direct"]
        variants[scene, "D"] = bodies[scene, "qcp"]
        for key in "ABC":
            packet = json.loads(bodies[scene, "qcp"])
            if key in "AB":
                del packet["messages"][1:3]
            if key in "AC":
                del packet["tools"]
            variants[scene, key] = json.dumps(packet, ensure_ascii=False, separators=(",", ":")).encode()
    return variants


def project34(rect, x, y):
    """Map a validated normalized point back to thousandths of a full PNG pixel."""
    left, top, right, bottom = rect
    return left * 1000 + x * (right - left), top * 1000 + y * (bottom - top)


def crop34(row, answer, observe):
    """Offline only. Return the original window point if the fragment agrees."""
    first = judge32(answer, dict(row, box=None))
    if not first["correct_effect"] or first["outside"]:
        return None

    point = json.loads(answer)["result"]
    width, height = row["size"]
    px, py = project34((0, 0, width, height), point["x"], point["y"])
    g = row["geometry"]
    left, top, right, bottom = g["Padding"]
    w, h = math.ceil((width - left - right) * 2/3), math.ceil((height - top - bottom) * 2/3)
    x = max(left, min(width - right - w, round(px/1000 - w/2)))
    y = max(top, min(height - bottom - h, round(py/1000 - h/2)))
    rect = (x, y, x + w, y + h)
    image = Image.open(io.BytesIO(row["png"])).crop(rect)
    buf = io.BytesIO()
    image.resize((round(w*1.5), round(h*1.5)), Image.Resampling.LANCZOS).save(buf, format="PNG")

    reply = observe(buf.getvalue(), rect)
    second = judge32(reply, dict(size=(w, h), geometry=dict(g, Padding=[0]*4), box=None))
    if not second["correct_effect"] or second["outside"]:
        return None

    # Translation cancels in the distance. Scale the 14 window units to the same integer grid.
    point = json.loads(reply)["result"]
    qx, qy = project34(rect, point["x"], point["y"])
    dx, dy = qx - px, qy - py
    return first["point"] if dx*dx + dy*dy < (14 * g["Scale"] * 10)**2 else None


def same_button35(png, padding, first, second):
    """Offline geometry only. Look for an isolated, high-contrast rectangular button."""
    return button_region35(button_mask35(png, padding), padding, first, second) is not None


BUTTON_CONTRAST35 = 32


def button_mask35(png, padding):
    image = Image.open(io.BytesIO(png))
    left, top, right, bottom = padding
    content = image.crop((left, top, image.width-right, image.height-bottom)).convert("L")
    # Infer the background from the frame even when buttons cover most of the image.
    w, h = content.size
    edges = ((0, 0, w, 1), (0, h-1, w, h), (0, 0, 1, h), (w-1, 0, w, h))
    histogram = list(map(sum, zip(*(content.crop(edge).histogram() for edge in edges))))
    background = histogram.index(max(histogram))
    # Keep partial pixels along antialiased edges.
    contrast = content.point(lambda value: abs(value-background))
    mask = contrast.point(lambda delta: 255 if delta >= BUTTON_CONTRAST35 else 0)

    # Keep the original mask for captions. In the geometry mask, a gap has
    # at most 1/5 of the weaker contrast two pixels away on either side.
    def flanks(dx, dy):
        a = contrast.crop((dx, dy, w+dx, h+dy))
        b = contrast.crop((-dx, -dy, w-dx, h-dy))
        return ImageChops.darker(a, b)

    reference = ImageChops.lighter(flanks(2, 0), flanks(0, 2))
    relief = ImageChops.subtract(contrast, reference.point(lambda value: value // 5))
    separated = relief.point(lambda value: 255 if value else 0)
    return contrast, mask, ImageChops.darker(mask, separated)


def button_region35(images, padding, first, second):
    """Return the matching rectangle in unpadded pixels, or None."""
    contrast, _, mask = images
    w, h = mask.size
    left, top = padding[:2]
    x0, x1 = sorted(x//1000-left for x, _ in (first, second))
    y0, y1 = sorted(y//1000-top for _, y in (first, second))
    if not (0 <= x0 <= x1 < w and 0 <= y0 <= y1 < h):
        return None
    ink = mask.load()

    def inset(x, y, dx, dy):
        # At 125% each logical pixel spans five quarters. Skip the first inner halo.
        # A letter or stroke can cross the middle scanline. Use the most
        # frequent contrast along each strip, excluding the corners.
        def level(offset):
            u, v = x + offset*dx, y + offset*dy
            strip = (u, t+1, u+1, b-1) if dx else (l+1, v, r-1, v+1)
            histogram = contrast.crop(strip).histogram()
            return histogram.index(max(histogram))

        edge, fill = level(0), level(2)
        # A quarter-wide edge may share a one-pixel gap with a half-wide edge.
        if fill and 0 <= x-3*dx < w and 0 <= y-3*dy < h:
            if (round(4 * level(-1) / fill) == 1 and round(4 * level(-2) / fill) == 2
                    and round(4 * level(-3) / fill) >= 4):
                return -250
        return (4 - round(4 * edge / max(edge, fill))) * 250

    def exterior(x, y):
        # A hole inside a letter can look like a button, but its surround is enclosed.
        pending, seen = [(x, y)], set()
        while pending:
            x, y = pending.pop()
            if ink[x, y] or (x, y) in seen:
                continue
            if x in (0, w-1) or y in (0, h-1):
                return True
            seen.add((x, y))
            pending.extend(((x, y-1), (x, y+1), (x+1, y), (x-1, y)))
        return False

    # Project two rows/columns together: a fractional corner may vanish on the
    # outer edge, while a letter may interrupt the inner one.
    # The point can lie in a quarter pixel removed by the gap mask.
    start = (min(first[1], second[1])+250)//1000 - top
    for t in range(min(start, h-2), 0, -1):
        anchor = x0
        if not (ink[anchor, t] or ink[anchor, t+1]):
            anchor += 1 if min(first[0], second[0]) % 1000 >= 750 else -1
        if not 0 <= anchor < w or ink[anchor, t-1] or not (ink[anchor, t] or ink[anchor, t+1]):
            continue
        row = bytes(mask.crop((0, t, w, t+2)).getprojection()[0])
        l, r = row.rfind(b"\0", 0, anchor) + 1, row.find(b"\0", anchor)
        if not 0 < l <= anchor < r or x1 > r or r-l < 3:
            continue
        column = bytes(mask.crop((l, 0, l+2, h)).getprojection()[1])
        b = column.find(b"\0", t)
        if b < y1 or b-t < 3:
            continue
        # A resampled gap may stay above the mask threshold but interrupt a solid side.
        sides = ((l+1, t, r-1, t+1), (l+1, b-1, r-1, b),
                 (l, t+1, l+1, b-1), (r-1, t+1, r, b-1))
        extrema = (contrast.crop(side).getextrema() for side in sides)
        if any(lo < BUTTON_CONTRAST35 or hi-lo >= BUTTON_CONTRAST35 for lo, hi in extrema):
            continue
        # Require a filled rectangle and an uninterrupted blank pixel around it.
        area = mask.crop((l, t, r, b)).histogram()[255]
        if area < 0.6 * (r-l) * (b-t) or mask.crop((l-1, t-1, r+1, b+1)).histogram()[255] != area:
            continue
        if not exterior(l-1, t-1):
            continue
        mx, my = (l+r)//2, (t+b)//2
        dl, dr = inset(l, my, 1, 0), inset(r-1, my, -1, 0)
        dt, db = inset(mx, t, 0, 1), inset(mx, b-1, 0, -1)
        if any(not ink[x, y] and not (dx > 0 and dy > 0)
               for x, dx in ((l, dl), (r-1, dr)) for y, dy in ((t, dt), (b-1, db))):
            continue
        xmin, xmax = (l+left)*1000 + dl, (r+left)*1000 - dr
        ymin, ymax = (t+top)*1000 + dt, (b+top)*1000 - db
        if all(xmin <= x < xmax and ymin <= y < ymax for x, y in (first, second)):
            return l - (dl < 0), t - (dt < 0), r + (dr < 0), b + (db < 0)
        return None
    return None


def caption36(mask, region):
    # Missing corner pixels are not part of the letters.
    l, t, r, b = region
    ink = mask.crop((l+1, t+1, r-1, b-1)).point(lambda value: 255-value)
    return ink.crop(ink.getbbox()).resize((32, 12), Image.Resampling.BOX).tobytes()


def similar36(reference, caption):
    difference = sum(abs(a-b) for a, b in zip(reference, caption))
    return difference <= 0.1 * 255 * len(reference)


def unique_button36(row, answer, recognize):
    """Offline only. Require one recognized label and keep the original window point."""
    first = judge32(answer, dict(row, box=None))
    if not first["correct_effect"] or first["outside"]:
        return None

    png, padding = row["png"], row["geometry"]["Padding"]
    words = recognize(png)
    labels = [box for text, box in words if text.casefold() == "сведения"]
    if len(labels) != 1:
        return None
    point = json.loads(answer)["result"]
    pixel = project34((0, 0, *row["size"]), point["x"], point["y"])
    images = button_mask35(png, padding)
    l, t, r, b = labels[0]
    target = button_region35(images, padding, pixel, (l*1000, t*1000))
    if not target or target != button_region35(images, padding, pixel, (r*1000-1, b*1000-1)):
        return None

    # Account for the other buttons in the probe's closed set of actions.
    reference = caption36(images[1], target)
    remaining = images[1].copy()
    remaining.paste(0, target)
    available = {"настройки", "выход"}
    for text, box in words:
        name = text.casefold()
        if name == "сведения":
            continue
        center = project34(box, 500, 500)
        region = button_region35(images, padding, center, center)
        if region is None:
            continue
        if region == target or name not in available:
            return None
        # Veto a visual duplicate even if OCR supplied a different valid name.
        if similar36(reference, caption36(images[1], region)):
            return None
        available.remove(name)
        remaining.paste(0, region)
    # An unaccounted solid tile can be a button whose label OCR missed.
    if remaining.reduce(8).getextrema()[1] == 255:
        return None
    return first["point"]


def snapshot41(png, token, geometry, elements):
    """Detect mixed parts of trusted observations, including identical window geometry."""
    parts = [token, digest(png), geometry, elements]
    return digest(json.dumps(parts, sort_keys=True, separators=(",", ":")).encode())


def observation41(scene, token):
    """Expose the window's controls in drawing order, without the evaluator's target."""
    elements = []
    row = layout32(scene, elements)
    png, geometry = row["png"], row["geometry"]
    return png, dict(id=token, snapshot_sha=snapshot41(png, token, geometry, elements),
                     geometry=geometry, elements=elements)


class Hint41:
    """Offline, single-threaded. Begin a fresh request on every window change."""
    current = None

    def begin(self, window):
        token = os.urandom(16).hex()
        self.current = (window, token)
        return token

    def accept(self, window, token, png, data, answer, geometry, goal=("Сведения", "version")):
        if self.current is None or token != self.current[1]:
            return None
        owner, _ = self.current
        self.current = None
        if (window != owner or data["id"] != token or data["geometry"] != geometry
                or data["snapshot_sha"] != snapshot41(png, token, geometry, data["elements"])):
            return None
        size = Image.open(io.BytesIO(png)).size
        point = judge32(answer, dict(size=size, geometry=geometry, box=None))["point"]
        name, effect = goal
        if point is None or json.loads(answer)["result"]["effect"] != effect:
            return None
        matches = [e for e in data["elements"] if e["name"].casefold() == name.casefold()]
        if len(matches) != 1 or not matches[0]["enabled"] or matches[0]["occluded"]:
            return None
        element = matches[0]
        l, t, r, b = element["bounds"]
        left, top, right, bottom = geometry["Crop"]
        x, y = point
        if left <= l <= x < r <= right and top <= t <= y < b <= bottom:
            return element["id"], point
        return None


def consistent42(png, geometry, elements, words, goal, point):
    """Compare every declared button with the full synthetic frame, including its neighbours."""
    padding, crop = geometry["Padding"], geometry["Crop"]
    images = button_mask35(png, padding)
    remaining = images[1].copy()
    unassigned = list(words)
    others = []
    pixel = tuple(padding[i]*1000 + round((x-crop[i])*geometry["Scale"]*10) for i, x in enumerate(point))
    for element in elements:
        bounds = [(x - crop[i % 2]) * geometry["Scale"] / 100 for i, x in enumerate(element["bounds"])]
        center = tuple(round((padding[i] + (bounds[i] + bounds[i+2]) / 2) * 1000) for i in (0, 1))
        target = element["name"].casefold() == goal.casefold()
        candidate = pixel if target else center
        region = button_region35(images, padding, center, candidate)
        # Fractional scaling can move a raster edge by one pixel.
        if not region or any(abs(x - y) > 1 for x, y in zip(region, bounds)):
            return False
        l, t, r, b = region
        parts = []
        for word in unassigned.copy():
            text, (x, y, u, v) = word
            if l <= x - padding[0] < u - padding[0] <= r and t <= y - padding[1] < v - padding[1] <= b:
                parts.append((x, text))
                unassigned.remove(word)
        if "".join(text for _, text in sorted(parts)).casefold() != element["name"].casefold():
            return False
        if target:
            reference = caption36(images[1], region)
        else:
            others.append(caption36(images[1], region))
        remaining.paste(0, region)
    # A missing button can also be absent from OCR.
    return (not any(similar36(reference, other) for other in others)
            and goal.casefold() not in "".join(text for text, _ in unassigned).casefold()
            and remaining.reduce(8).getextrema()[1] != 255)


class Hint42(Hint41):
    """Begin with (window, revision). The host supplies independent stamps and a final live read."""

    def begin(self, owner):
        self.latest = super().begin(owner)
        return self.latest

    def confirm(self, token, frame, controls, answer, geometry, recognize, current, goal=("Сведения", "version")):
        owner, png = frame
        source, data = controls
        hint = self.accept(owner, token, png, data, answer, geometry, goal)
        if hint is None or owner != source or owner is None or None in owner:
            return None
        # A cached recognition must identify the PNG it actually read.
        result = recognize(png)
        if result is None:
            return None
        source_sha, words = result
        if source_sha != digest(png) or not words:
            return None
        if not consistent42(png, geometry, data["elements"], words, goal[0], hint[1]):
            return None
        if current() == owner and self.latest == token:
            return hint
        return None


TRIALS46 = {"stable": "AA", "leave": "B", "return": "A", "aba": "BA", "burst": "BABABABA",
            "gap": "BA", "silent": "BA", "both": "BA", "recovery": "A"}


def desktop46(stack, name, create=False):
    import win32service

    previous = win32service.GetThreadDesktop(threading.get_native_id())
    stack.callback(previous.Detach)  # GetThreadDesktop returns a borrowed handle.
    # pywin32 calls CreateDesktopW / OpenDesktopW. No DESKTOP_SWITCHDESKTOP access.
    desktop = (win32service.CreateDesktop(name, 0, 0xCF, None) if create else
               win32service.OpenDesktop(name, 0, False, 0xCF))
    stack.callback(desktop.CloseDesktop)
    desktop.SetThreadDesktop()
    stack.callback(previous.SetThreadDesktop)
    import win32gui
    return win32gui


class Marker411:
    key = "CU411.TestMarker"
    fields = {"session": {"type": "string"}, "window": {"const": "A"}, "generation": {"type": "integer"},
              "valid": {"const": True}, "owner": {"type": "integer"}}

    def __init__(self, gui, windows, epoch):
        import ctypes as c
        import ctypes.wintypes as w

        self.gui, self.windows, self.epoch = gui, windows, epoch
        self.user = c.WinDLL("user32", use_last_error=True)
        self.user.GetPropW.argtypes = [w.HWND, w.LPCWSTR]
        self.user.GetPropW.restype = w.HANDLE
        self.user.SetPropW.argtypes = [w.HWND, w.LPCWSTR, w.HANDLE]
        self.last = self.outcome = None

    def read(self, label):
        return self.user.GetPropW(self.windows[label], self.key) or 0

    def live(self, stamp, owner):
        a = self.windows["A"]
        return stamp["owner"] == owner and self.gui.GetActiveWindow() == a and self.gui.GetFocus() == a

    def decide(self, args, owner):
        if args == {"op": "state"}:
            return "state"
        op = args.pop("op", None)
        current = args.pop("current", None) if op == "issue" else None
        number, stamp = args.get("operation"), args.get("stamp")
        if (op not in ("issue", "apply", "revoke") or args.keys() != {"epoch", "operation", "action", "stamp"}
                or args["epoch"] != self.epoch or args["action"] != "marker" or type(number) is not int or number < 1
                or not isinstance(stamp, dict) or stamp.keys() != self.fields.keys()
                or not isinstance(stamp["session"], str) or stamp["valid"] is not True or stamp["window"] != "A"
                or type(stamp["owner"]) is not int or type(stamp["generation"]) is not int):
            return "invalid"
        if op == "issue" and (self.last is None or number > self.last["operation"]):
            if stamp != current or not self.live(stamp, owner):
                return "invalid"
            self.last, self.outcome = args, "issued"
        if args != self.last:
            return "invalid"
        if op == "issue" or self.outcome != "issued":
            return self.outcome
        if op == "revoke":
            self.outcome = "revoked"
            return self.outcome
        self.outcome = "stale"
        if not self.live(stamp, owner):
            return self.outcome
        if not self.user.SetPropW(self.windows["A"], self.key, self.read("A") + 1):
            raise RuntimeError("Synthetic marker write failed")
        self.outcome = "duplicate"
        return "written"

    def call(self, args, owner):
        outcome = self.decide(args, owner)
        return dict(outcome=outcome, epoch=self.epoch, a=self.read("A"), b=self.read("B"))


def windows46(with_marker):
    import ctypes as c
    import uuid
    import win32con as wc

    with ExitStack() as stack:
        name = "cu46_" + uuid.uuid4().hex
        gui = desktop46(stack, name, create=True)
        windows = {}
        for label in "AB":
            hwnd = gui.CreateWindow("STATIC", label, wc.WS_OVERLAPPEDWINDOW, 10, 10, 150, 100, 0, 0, 0, None)
            stack.callback(gui.DestroyWindow, hwnd)
            gui.ShowWindow(hwnd, wc.SW_SHOWNOACTIVATE)
            windows[label] = hwnd

        def activate(hwnd):
            gui.SetActiveWindow(hwnd)
            gui.SetFocus(hwnd)
            gui.PumpWaitingMessages()
            active = gui.GetActiveWindow()
            if active != hwnd or gui.GetFocus() != hwnd:
                raise RuntimeError("Synthetic window activation failed")
            return active

        active = activate(windows["A"])
        owner = 0
        marker = Marker411(gui, windows, name) if with_marker else None
        print(json.dumps([name, threading.get_native_id(), windows]), flush=True)
        for line in sys.stdin:
            sequence = line.strip()
            if sequence == "owner":
                print(owner, flush=True)
                continue
            if marker and sequence.startswith("{"):
                print(json.dumps(marker.call(json.loads(sequence), owner)), flush=True)
                continue
            if sequence not in TRIALS46.values():
                raise ValueError("Unknown window sequence")
            actual = []
            for label in sequence:
                current = activate(windows[label])
                if current != active:
                    owner += 1
                    active = current
                actual.append(gui.GetWindowText(current))
            # End of this synthetic batch, independent of both measured streams.
            c.windll.user32.NotifyWinEvent(wc.EVENT_OBJECT_NAMECHANGE, c.c_void_p(gui.GetActiveWindow()), 0, 0)
            print("".join(actual), flush=True)


def serve46(stamp, trial, marker):
    tools = [{"name": "stamp", "description": "Read the current synthetic window stamp.",
              "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False}},
             {"name": "trial", "description": "Run an isolated window transition trial.",
              "inputSchema": {"type": "object", "required": ["mode", "to"], "additionalProperties": False,
                              "properties": {"mode": {"type": "string"}, "to": {"type": "string"}},
                              "oneOf": [{"properties": {"mode": {"const": key}, "to": {"const": value}}}
                                        for key, value in TRIALS46.items()]}}]
    if marker:
        fields = Marker411.fields
        binding = {"op": {"enum": ["issue", "apply", "revoke"]}, "operation": {"type": "integer", "minimum": 1},
                   "epoch": {"type": "string"}, "action": {"const": "marker"},
                   "stamp": {"type": "object", "properties": fields, "required": list(fields), "additionalProperties": False}}
        tools.append({"name": "marker", "description": "Read, issue, apply or revoke a synthetic marker on window A.",
                      "inputSchema": {"type": "object", "oneOf": [
                          {"properties": {"op": {"const": "state"}}, "required": ["op"], "additionalProperties": False},
                          {"properties": binding, "required": list(binding), "additionalProperties": False}]}})
    for line in sys.stdin:
        msg = json.loads(line)
        if "id" not in msg:
            continue
        method = msg["method"]
        response = {"jsonrpc": "2.0", "id": msg["id"]}
        if method == "initialize":
            response["result"] = {"protocolVersion": "2024-11-05", "capabilities": {"tools": {}},
                                  "serverInfo": {"name": "cu-window", "version": "1"}}
        elif method == "tools/list":
            response["result"] = {"tools": tools}
        elif method == "tools/call":
            params = msg["params"] if isinstance(msg.get("params"), dict) else {}
            args = params.get("arguments", {})
            if params.get("name") == "stamp" and args == {}:
                data = stamp()
            elif marker and params.get("name") == "marker":
                data = marker(args)
            elif params.get("name") == "trial" and any(
                    args == {"mode": mode, "to": seq} for mode, seq in TRIALS46.items()):
                data = trial(args["mode"], args["to"])
            else:
                data = None
            if data is None:
                response["error"] = {"code": -32602, "message": "Invalid window trial or stamp"}
            else:
                response["result"] = {"content": [], "structuredContent": data, "isError": False}
        else:
            response["error"] = {"code": -32601, "message": "Unknown method"}
        print(json.dumps(response), flush=True)


def watch46(child, stack, with_owner, with_marker):
    import ctypes as c
    import ctypes.wintypes as w
    import uuid
    import win32con as wc

    def reply():
        timeout = threading.Timer(3, child.kill)
        timeout.start()
        try:
            line = child.stdout.readline()
            if not line:
                raise RuntimeError("Missing window process response")
            return line.strip()
        finally:
            timeout.cancel()

    name, tid, windows = json.loads(reply())
    gui = desktop46(stack, name)
    labels = {hwnd: label for label, hwnd in windows.items()}
    user = c.WinDLL("user32", use_last_error=True)
    event_type = c.WINFUNCTYPE(None, w.HANDLE, w.DWORD, w.HWND, w.LONG, w.LONG, w.DWORD, w.DWORD)

    class ThreadInfo(c.Structure):
        _fields_ = [("size", w.DWORD), ("flags", w.DWORD), ("active", w.HWND),
                    ("other_windows", w.HWND * 5), ("caret", w.RECT)]

    user.GetGUIThreadInfo.argtypes = [w.DWORD, c.POINTER(ThreadInfo)]
    user.SetWinEventHook.argtypes = [w.DWORD, w.DWORD, w.HANDLE, event_type, w.DWORD, w.DWORD, w.DWORD]
    user.SetWinEventHook.restype = w.HANDLE
    user.UnhookWinEvent.argtypes = [w.HANDLE]

    def read():
        info = ThreadInfo(c.sizeof(ThreadInfo))
        if not user.GetGUIThreadInfo(tid, c.byref(info)):
            raise c.WinError(c.get_last_error())
        return labels[info.active]

    foreground, focus = wc.EVENT_SYSTEM_FOREGROUND, wc.EVENT_OBJECT_FOCUS
    marker = wc.EVENT_OBJECT_NAMECHANGE
    streams = {foreground: [], focus: [], marker: []}
    hooks = {}

    @event_type
    def event(hook, code, hwnd, obj, sub, thread, tick):
        if hwnd in labels:
            streams[code].append(labels[hwnd])

    def listen(code):
        handle = user.SetWinEventHook(code, code, None, event, child.pid, tid, wc.WINEVENT_OUTOFCONTEXT)
        if not handle:
            raise c.WinError(c.get_last_error())
        hooks[code] = handle

    def stop(code):
        if code in hooks and not user.UnhookWinEvent(hooks.pop(code)):
            raise c.WinError(c.get_last_error())

    for code in streams:
        listen(code)
        stack.callback(stop, code)
    session, active, generation = uuid.uuid4().hex, read(), 0

    def stamp(raw=False):
        window = read()
        data = dict(session=session, window=window, generation=generation, valid=raw or window == active)
        if with_owner:
            print("owner", file=child.stdin, flush=True)
            data["owner"] = int(reply())
        return data

    def trial(mode, sequence):
        nonlocal session, active, generation
        for stream in streams.values():
            stream.clear()
        if mode in ("gap", "silent", "both"):
            stop(foreground)
        if mode in ("gap", "both"):
            stop(focus)
        print(sequence, file=child.stdin, flush=True)
        actual = reply()
        raw = stamp(raw=True)
        deadline = time.monotonic() + 1
        while not streams[marker]:
            gui.PumpWaitingMessages()
            if not streams[marker]:
                if time.monotonic() >= deadline:
                    raise TimeoutError("Missing synthetic batch marker")
                time.sleep(0.001)
        for code in streams.keys() - hooks.keys():
            listen(code)
        events, focused = streams[foreground], streams[focus]
        for label in events:
            if active != label:
                active = label
                generation += 1
        if events:
            print(json.dumps({"jsonrpc": "2.0", "method": "notifications/cu_window",
                              "params": {"generation": generation}}), flush=True)
        confirmed = stamp()
        # BOTH streams can miss A -> B -> A. Only the consumer compares owner.
        if mode == "gap" or events != focused or not confirmed["valid"]:
            confirmed["valid"] = False
            session, active, generation = uuid.uuid4().hex, confirmed["window"], 0
        return dict(raw=raw, confirmed=confirmed, events="".join(events), focus="".join(focused), actual=actual)

    def call_marker(args):
        if not isinstance(args, dict) or "current" in args:
            args = {}
        if args.get("op") == "issue":
            args["current"] = stamp()
        print(json.dumps(args), file=child.stdin, flush=True)
        return json.loads(reply())

    serve46(stamp, trial, call_marker if with_marker else None)


def observe46(with_owner, with_marker):
    mode = "--windows-4-11" if with_marker else "--windows-4-6"
    with subprocess.Popen([sys.executable, "-I", "-B", "-u", __file__, mode],
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True,
                          creationflags=subprocess.CREATE_NO_WINDOW) as child:
        try:
            with ExitStack() as stack:
                watch46(child, stack, with_owner, with_marker)
        finally:
            child.stdin.close()
            try:
                child.wait(timeout=2)
            except subprocess.TimeoutExpired:
                child.kill()
                raise
        if child.returncode:
            raise RuntimeError("Window process failed")


def main():
    parser = argparse.ArgumentParser()
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--observe", action="store_true")
    mode.add_argument("--observe-3-2", action="store_true")
    mode.add_argument("--observe-4-1", action="store_true")
    mode.add_argument("--observe-4-6", action="store_true")
    mode.add_argument("--observe-4-7", action="store_true")
    mode.add_argument("--observe-4-11", action="store_true")
    mode.add_argument("--windows-4-6", action="store_true", help=argparse.SUPPRESS)
    mode.add_argument("--windows-4-11", action="store_true", help=argparse.SUPPRESS)
    mode.add_argument("--self-test", action="store_true")
    mode.add_argument("--self-test-2", action="store_true")
    mode.add_argument("--self-test-3", action="store_true")
    mode.add_argument("--self-test-3-2", action="store_true")
    mode.add_argument("--model-port", type=int)
    args = parser.parse_args()
    if args.observe_4_6 or args.observe_4_7 or args.observe_4_11:
        return observe46(args.observe_4_7 or args.observe_4_11, args.observe_4_11)
    if args.windows_4_6 or args.windows_4_11:
        return windows46(args.windows_4_11)
    if not __debug__:
        raise RuntimeError("Run without -O so contract checks are enabled")
    if args.observe or args.observe_3_2 or args.observe_4_1:
        return observe(args.observe_3_2, args.observe_4_1)
    if args.model_port is not None and not 1 <= args.model_port <= 65535:
        parser.error("Expected a loopback port between 1 and 65535")
    tests = Stage3Checks if args.self_test_3 else Stage2Checks if args.self_test_2 else ProbeChecks
    if args.self_test_3_2:
        tests = Stage32Checks
    result = unittest.TextTestRunner().run(unittest.defaultTestLoader.loadTestsFromTestCase(tests))
    if not result.wasSuccessful():
        raise SystemExit(1)
    if args.self_test_3_2:
        invalid = {(18, "direct"): '\u00a0{"result":{"status":"missing"}}',
                   (2, "qcp"): '{"result":{"x":10,"y":500,"effect":"version"}}'}  # left padding
        report, rows = capture32(lambda r: invalid.get((r["scene"], r["route"]), mock32(r)))
        assert len(rows) == 48 and report["passed"] == report["accepted"] == 46
        for row in rows:
            key = row["scene"], row["route"]
            verdict = row["verdict"]
            assert row["accepted"] == verdict["pass"] == (key not in invalid)
            if key in invalid:
                assert verdict["format"] == verdict["outside"] == (key == (2, "qcp"))
                assert row["response"] == invalid[key] and row["response_sha256"] == digest(invalid[key].encode())
                check_output3(row, None)
        assert len(set(matrix33(rows).values())) == 50
    else:
        report = capture3()[0] if args.self_test_3 else capture2()[0] if args.self_test_2 else experiment(args.model_port)
    print(json.dumps({"unit_tests": result.testsRun, **report}))


if __name__ == "__main__":
    main()
