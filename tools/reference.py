"""Generate offline synthetic fixtures using only the Python standard library."""
import base64
import json
import sys
from email import policy
from email.message import EmailMessage
from email.parser import BytesParser
from pathlib import Path


def build():
    msg = EmailMessage(policy=policy.SMTP)
    msg["Message-ID"] = "<synthetic@example.invalid>"
    msg["From"] = "sender@example.invalid"
    msg["To"] = "recipient@example.invalid"
    msg["Subject"] = "Тест"
    msg.set_content("Test")
    msg.add_alternative("<html><body>Тест 🌍</body></html>", subtype="html")
    msg.add_attachment(b"abc", maintype="application", subtype="octet-stream",
                       filename="test.bin")
    parsed = BytesParser(policy=policy.default).parsebytes(msg.as_bytes())
    html = parsed.get_body(preferencelist=("html",)).get_content().strip()
    assert next(parsed.iter_attachments()).get_payload(decode=True) == b"abc"
    body = html.encode("utf-16-le")
    cases = []
    for name, blob, expected in [
        ("mime-html", b"\x00\xff\x01" + body + b"\xff", html),
        ("subject-only", str(parsed["Subject"]).encode("utf-16-le"), None),
        ("truncated", body[:-1], None),
        ("ambiguous", body + body, None),
        ("wrong-endian", html.encode("utf-16-be"), None),
    ]:
        cases.append(dict(name=name, data=base64.b64encode(blob).decode("ascii"),
                          expected=expected))
    return json.dumps(cases, indent=2, ensure_ascii=False) + "\n"


if __name__ == "__main__":
    path = Path(__file__).resolve().parents[1] / "tests/Olk15.Reader.Tests/reference.json"
    content = build()
    if sys.argv[1:] == ["--check"]:
        if path.read_text(encoding="utf-8") != content:
            raise SystemExit("Synthetic fixtures differ")
    else:
        path.write_text(content, encoding="utf-8")
