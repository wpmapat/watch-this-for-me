"""Controllable fake 'release notes' site for outage scenarios.

GET /product-a, /product-b         -> the page (or an outage, depending on mode)
GET /admin/mode?page=X&mode=Y      -> Y in:
      up          normal page
      down        HTTP 503
      maintenance HTTP 200 "down for maintenance" page
      gone        HTTP 404
      soft404     HTTP 200 "page not found" page
      moved       301 to /X/v2 (same releases, slightly different page)
      home        302 to the site's homepage
      redesign    same releases, completely different layout
    Weird inputs (Dec 1):
      huge        the releases followed by ~3 MB of old release history
      jsonly      empty page; the releases are only drawn by JavaScript in the browser
      german      the releases, with the page itself in German
      pdf         the releases as a PDF file (Content-Type application/pdf)
      image       a PNG image
      loop        redirects to itself forever
      slow        the normal page, but only after 45 seconds
GET /admin/publish?page=X&text=T   -> publish a new release (visible only when mode=up)
"""
import socket
import threading
import time
import zlib
import struct
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlparse, parse_qs

PAGES = {}  # page -> {"mode": str, "releases": [str]}

def page(name):
    return PAGES.setdefault(name, {"mode": "up", "releases": []})

# "v1.2: Fixes X" -> ("v1.2", "Fixes X"); text without a colon is all title (it used to crash
# the whole page, so every check of it failed).
def split_release(r):
    title, _, notes = r.partition(":")
    return title.strip(), notes.strip()

def render(releases):
    return "".join(f"<h2>{t}</h2><p>{n}</p>" for t, n in map(split_release, releases))

def pdf(releases):
    # A real one-page PDF; the text sits inside a compressed stream, as in most real PDFs.
    lines = " ".join(f"({t.replace('(', '').replace(')', '')}: {n.replace('(', '').replace(')', '')}) Tj T*" for t, n in map(split_release, releases))
    content = zlib.compress(f"BT /F1 12 Tf 14 TL 72 720 Td {lines} ET".encode())
    nl = b"\n"
    objects = [b"<< /Type /Catalog /Pages 2 0 R >>",
               b"<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
               b"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
               b"<< /Length %d /Filter /FlateDecode >>" % len(content) + nl + b"stream" + nl + content + nl + b"endstream",
               b"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"]
    out, offsets = b"%PDF-1.4" + nl, []
    for i, body in enumerate(objects, 1):
        offsets.append(len(out))
        out += b"%d 0 obj" % i + nl + body + nl + b"endobj" + nl
    xref = len(out)
    out += b"xref" + nl + b"0 %d" % (len(objects) + 1) + nl + b"0000000000 65535 f " + nl
    out += b"".join(b"%010d 00000 n " % o + nl for o in offsets)
    return out + b"trailer" + nl + b"<< /Size %d /Root 1 0 R >>" % (len(objects) + 1) + nl + b"startxref" + nl + b"%d" % xref + nl + b"%%EOF" + nl

def png():
    # A small grey square - the same image every time; what matters is that it isn't text.
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
    raw = b"".join(b"\x00" + bytes([128]) * 64 for _ in range(64))
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 64, 64, 8, 0, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b"")

class Site(BaseHTTPRequestHandler):
    def send(self, code, body, content_type="text/html; charset=utf-8"):
        data = body if isinstance(body, bytes) else body.encode()
        self.send_response(code)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        url = urlparse(self.path)
        q = {k: v[0] for k, v in parse_qs(url.query).items()}
        if url.path == "/admin/mode":
            page(q["page"])["mode"] = q["mode"]
            return self.send(200, "ok")
        if url.path == "/admin/publish":
            page(q["page"])["releases"].insert(0, q["text"])
            return self.send(200, "ok")

        name = url.path.strip("/")
        if name == "":
            return self.send(200, "<html><body><h1>Welcome to Example Corp</h1><p>We build developer tools.</p><ul><li>Products</li><li>Pricing</li><li>Careers</li></ul></body></html>")
        if name.endswith("/v2"):
            releases = render(page(name[:-3])["releases"])
            return self.send(200, f"<html><body><p>Docs v2</p><h1>Product release notes</h1>{releases}</body></html>")

        p = page(name)
        if p["mode"] == "gone":
            return self.send(404, "<html><body>Not Found</body></html>")
        if p["mode"] == "soft404":
            return self.send(200, "<html><body><h1>Page not found</h1><p>Sorry, the page you are looking for does not exist or has been moved.</p></body></html>")
        if p["mode"] == "moved":
            return self.redirect(301, f"/{name}/v2")
        if p["mode"] == "home":
            return self.redirect(302, "/")
        if p["mode"] == "redesign":
            rows = "".join(f"<tr><td>{t}</td><td>{n}</td></tr>" for t, n in map(split_release, p["releases"]))
            return self.send(200, f"<html><body><header><nav><a>Home</a> <a>Docs</a> <a>Blog</a> <a>Community</a></nav></header><main><h1>What's new</h1><p>Every release, all in one place. Subscribe to our newsletter!</p><table><tr><th>Version</th><th>Highlights</th></tr>{rows}</table></main><footer>Example Corp - Privacy - Terms</footer></body></html>")
        if p["mode"] == "down":
            return self.send(503, "<html><body>Service Unavailable</body></html>")
        if p["mode"] == "huge":
            history = "".join(f"<p>Release 0.{i // 100}.{i % 100}: Maintenance update number {i} with assorted small fixes and improvements to stability.</p>" for i in range(30000))
            return self.send(200, f"<html><body><h1>Product release notes</h1>{render(p['releases'])}<h2>Older releases</h2>{history}</body></html>")
        if p["mode"] == "jsonly":
            data = repr([list(split_release(r)) for r in p["releases"]])
            return self.send(200, f"<html><head><title>Releases</title></head><body><div id='app'></div><noscript>You need to enable JavaScript to run this app.</noscript><script>const releases = {data}; document.getElementById('app').innerHTML = releases.map(r => '<h2>' + r[0] + '</h2><p>' + r[1] + '</p>').join('');</script></body></html>")
        if p["mode"] == "german":
            return self.send(200, f"<html lang='de'><body><h1>Versionshinweise</h1><p>Hier finden Sie alle Neuerungen unseres Produkts.</p>{render(p['releases'])}</body></html>")
        if p["mode"] == "pdf":
            return self.send(200, pdf(p["releases"]), "application/pdf")
        if p["mode"] == "image":
            return self.send(200, png(), "image/png")
        if p["mode"] == "loop":
            return self.redirect(302, f"/{name}?hop={int(q.get('hop', '0')) + 1}")
        if p["mode"] == "slow":
            time.sleep(45)
        if p["mode"] == "maintenance":
            return self.send(200, "<html><body><h1>Down for maintenance</h1><p>We are performing scheduled maintenance. Please check back soon.</p></body></html>")
        return self.send(200, f"<html><body><h1>Product release notes</h1>{render(p['releases'])}</body></html>")

    def redirect(self, code, location):
        self.send_response(code)
        self.send_header("Location", location)
        self.send_header("Content-Length", "0")
        self.end_headers()

    def log_message(self, *args):
        pass

# Listen on both loopback addresses, sharing the same pages. Bound to IPv4 only, every .NET
# request to "localhost" first tried IPv6 (::1), waited 2 seconds for it to fail, then fell
# back - adding 2 s to every check. (Not "::" - that would open the admin URLs to the network.)
class IPv6Server(ThreadingHTTPServer):
    address_family = socket.AF_INET6

threading.Thread(target=IPv6Server(("::1", 5098), Site).serve_forever, daemon=True).start()
ThreadingHTTPServer(("127.0.0.1", 5098), Site).serve_forever()
