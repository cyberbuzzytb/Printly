"""Prints through the real Windows print path without a printer.

Uses a temporary "Microsoft Print to PDF" queue that writes to a file, a running PrintlyService.exe and the same
requests a phone and the settings page make, then looks at the pages that came out. Needs administrator rights and
PyMuPDF, and changes the PC's printers, so it is meant for a throwaway machine such as a GitHub Actions runner.

    python print_to_pdf.py path\\to\\PrintlyService.exe output-folder
"""
import json, os, shutil, struct, subprocess, sys, time, urllib.request
import pymupdf

SERVICE, OUT = os.path.abspath(sys.argv[1]), os.path.abspath(sys.argv[2])
QUEUE, PORT_FILE = "Printly Test", r"C:\printly-test\out.pdf"
ADMIN = os.path.join(os.environ["ProgramData"], "Printly", "admin.json")
failures = []


def powershell(command):
    subprocess.run(["powershell", "-NoProfile", "-Command", "$ErrorActionPreference='Stop'; " + command], check=True)


def api(path, body=None):
    with open(ADMIN) as f: admin = json.load(f)
    request = urllib.request.Request(f"http://127.0.0.1:{admin['port']}{path}", None if body is None else json.dumps(body).encode(),
                                     {"Authorization": "Bearer " + admin["token"], "Content-Type": "application/json"})
    data = urllib.request.urlopen(request, timeout=20).read()
    return json.loads(data) if data[:1] in b"{[" and data else None


def wait(what, probe, seconds=60):
    until = time.time() + seconds
    while time.time() < until:
        try:
            value = probe()
            if value: return value
        except (OSError, ValueError, KeyError): pass
        time.sleep(0.5)
    raise TimeoutError("Timed out waiting for " + what)


def job_state(job): return next((j["state"] for j in api("/api/state")["jobs"] if j["id"] == job and j["printer"] == QUEUE), "")


def attribute(tag, name, value):
    value = value if isinstance(value, bytes) else value.encode()
    return bytes([tag]) + struct.pack(">H", len(name)) + name.encode() + struct.pack(">H", len(value)) + value


def print_from_phone(document, **job):
    """Print-Job as Android's built-in service sends it. Returns the job id."""
    state = api("/api/state")
    path = next(p["path"] for p in state["printers"] if p["name"] == QUEUE)
    body = b"\x02\x00\x00\x02\x00\x00\x00\x01\x01" + attribute(0x47, "attributes-charset", "utf-8") + attribute(0x48, "attributes-natural-language", "en") \
        + attribute(0x45, "printer-uri", f"ipp://localhost:{state['port']}{path}") + attribute(0x49, "document-format", "application/pdf") + b"\x02"
    for name, (tag, value) in job.items(): body += attribute(tag, name.replace("_", "-"), value)
    request = urllib.request.Request(f"http://localhost:{state['port']}{path}", body + b"\x03" + document, {"Content-Type": "application/ipp"})
    answer = urllib.request.urlopen(request, timeout=30).read()
    assert struct.unpack(">H", answer[2:4])[0] < 0x400, "Printly refused the job"
    at = answer.index(b"\x00\x06job-id") + 8
    return struct.unpack(">i", answer[at + 2:at + 6])[0]


def landscape_pages(count):
    doc = pymupdf.open()
    for n in range(count):
        page = doc.new_page(width=842, height=595)
        # A different gray per page, so the order can be read back from the printed sheet.
        page.draw_rect(page.rect, fill=[0.15 + 0.2 * n] * 3, color=None)
        page.insert_text((330, 400), str(n + 1), fontsize=320, color=(1, 1, 1))
    return doc.tobytes()


def finish(name, job):
    state = wait(name + " to print", lambda: (s := job_state(job)).startswith(("Printed", "Failed", "Removed")) and s, 90)
    if state != "Printed": raise RuntimeError(state)
    def complete():
        with pymupdf.open(PORT_FILE) as d: return d.page_count > 0
    wait(name + " file", lambda: os.path.exists(PORT_FILE) and complete())
    target = os.path.join(OUT, name + ".pdf")
    shutil.copy(PORT_FILE, target); os.remove(PORT_FILE)
    doc = pymupdf.open(target)
    for i, page in enumerate(doc): page.get_pixmap(dpi=60).save(os.path.join(OUT, f"{name}-{i + 1}.png"))
    mm = [round(v / 72 * 25.4) for v in (doc[0].rect.width, doc[0].rect.height)]
    print(f"{name}: {doc.page_count} page(s), {mm[0]} x {mm[1]} mm")
    return doc, mm


def check(name, good, detail=""):
    print(("  ok    " if good else "  WRONG ") + name + (" " + str(detail) if detail else ""))
    if not good: failures.append(name)


def colorful(page):
    pix = page.get_pixmap(dpi=40, colorspace=pymupdf.csRGB); s = pix.samples
    return any(max(s[i:i + 3]) - min(s[i:i + 3]) > 40 for i in range(0, len(s), 3))


def ink_box(page):
    """The dark area of the page as fractions of its size: left, top, right, bottom."""
    pix = page.get_pixmap(dpi=50, colorspace=pymupdf.csGRAY)
    dark = [(x, y) for y in range(pix.height) for x in range(pix.width) if pix.samples[y * pix.stride + x] < 150]
    xs, ys = [d[0] for d in dark], [d[1] for d in dark]
    return min(xs) / pix.width, min(ys) / pix.height, max(xs) / pix.width, max(ys) / pix.height


def shades(page, columns, rows):
    """The background gray in the corner of each cell, in reading order."""
    pix = page.get_pixmap(dpi=50, colorspace=pymupdf.csGRAY); found = []
    for r in range(rows):
        for c in range(columns):
            x, y = int((c + 0.2) / columns * pix.width), int((r + 0.2) / rows * pix.height)
            found.append(pix.samples[y * pix.stride + x])
    return found


def settings(**change): api("/api/printer", {"name": QUEUE, **change})
def test_page(name): return finish(name, api("/api/test-print", {"name": QUEUE})["jobId"])


os.makedirs(OUT, exist_ok=True); os.makedirs(os.path.dirname(PORT_FILE), exist_ok=True)
powershell(f"Add-PrinterPort -Name '{PORT_FILE}'; Add-Printer -Name '{QUEUE}' -DriverName 'Microsoft Print To PDF' -PortName '{PORT_FILE}'")
service = subprocess.Popen([SERVICE, "--console"], stdout=subprocess.DEVNULL)
try:
    wait("the printer list", lambda: os.path.exists(ADMIN) and any(p["name"] == QUEUE for p in api("/api/state")["printers"]))
    settings(shared=True, media="iso_a4_210x297mm")
    wait("sharing", lambda: api("/api/state")["running"])

    doc, mm = test_page("normal")
    check("one A4 page", doc.page_count == 1 and mm == [210, 297], mm)
    check("in color", colorful(doc[0]))
    box = ink_box(doc[0])
    check("the frame is 10 mm from every edge", all(abs(a - b) < 0.02 for a, b in zip(box, (10 / 210, 10 / 297, 200 / 210, 287 / 297))), [round(b, 3) for b in box])

    settings(alwaysMonochrome=True)
    doc, _ = test_page("black-and-white")
    # Turning colors to gray is the driver's job, and Print to PDF doesn't do it: this shows what happens, it can't fail Printly.
    print("  note  Print to PDF", "kept the colors" if colorful(doc[0]) else "printed in gray")
    settings(alwaysMonochrome=False)

    settings(pagesPerSheet=2)
    doc, mm = test_page("two-per-sheet")
    check("two pages on one sheet turned sideways", doc.page_count == 1 and mm in ([297, 210], [210, 297]), mm)
    doc, mm = finish("two-landscape-pages", print_from_phone(landscape_pages(2), orientation_requested=(0x23, struct.pack(">i", 3))))
    check("sideways pages stacked on an upright sheet", doc.page_count == 1 and mm == [210, 297], mm)
    tones = shades(doc[0], 1, 2); check("in order", tones == sorted(tones) and tones[-1] - tones[0] > 25, tones)

    settings(pagesPerSheet=1)
    doc, mm = finish("two-per-sheet-chosen-on-phone", print_from_phone(landscape_pages(2), number_up=(0x21, struct.pack(">i", 2))))
    check("the phone's own choice of two per sheet", doc.page_count == 1 and mm == [210, 297], mm)

    settings(pagesPerSheet=4)
    doc, mm = test_page("four-per-sheet")
    check("four pages on one upright sheet", doc.page_count == 1 and mm == [210, 297], mm)
    doc, mm = finish("four-landscape-pages", print_from_phone(landscape_pages(4), orientation_requested=(0x23, struct.pack(">i", 3))))
    tones = shades(doc[0], 2, 2); check("sideways pages in order", doc.page_count == 1 and tones == sorted(tones) and tones[-1] - tones[0] > 90, tones)
    settings(pagesPerSheet=1)

    settings(addPaper={"width": 12, "height": 20, "unit": "cm"})
    own = next(p for p in api("/api/state")["printers"] if p["name"] == QUEUE)["customPapers"][0]["pwg"]
    settings(media=own)
    doc, mm = test_page("own-size")
    print("  note  Print to PDF", "used the size" if mm == [120, 200] else "refused the size, as some drivers do")
    check("the whole frame is on the paper", min(ink_box(doc[0])[:2]) > 0.005 and max(ink_box(doc[0])[2:]) < 0.995)
    settings(media="iso_a4_210x297mm")

    subprocess.run(["powershell", "-NoProfile", "-Command", f"(Get-CimInstance Win32_Printer -Filter \"Name='{QUEUE}'\") | Invoke-CimMethod -MethodName Pause"], check=True, stdout=subprocess.DEVNULL)
    job = api("/api/test-print", {"name": QUEUE})["jobId"]
    try: check("a stuck print is reported", True, wait("the stuck job", lambda: (s := job_state(job)).startswith("Not printed yet") and s, 240))
    except TimeoutError: check("a stuck print is reported", False, job_state(job))
    subprocess.run(["powershell", "-NoProfile", "-Command", f"(Get-CimInstance Win32_Printer -Filter \"Name='{QUEUE}'\") | Invoke-CimMethod -MethodName Resume"], check=True, stdout=subprocess.DEVNULL)
    finish("after-resuming", job); check("and prints once the queue runs again", True)
finally:
    service.terminate()
    log = os.path.join(os.environ["ProgramData"], "Printly", "protocol.log")
    if os.path.exists(log): shutil.copy(log, OUT)

if failures: sys.exit("Wrong: " + "; ".join(failures))
print("Everything came out right.")
