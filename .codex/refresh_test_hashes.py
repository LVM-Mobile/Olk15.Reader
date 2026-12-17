"""Rebuild the test-only hash manifest with the sibling Mail-Archiver calendar formatter."""
import os
from pathlib import Path
import subprocess
import tempfile

projects = Path(__file__).resolve().parents[2]
imap = projects / "Olk15.IMAP"
helper = (projects / "mail-archiver/Services/Shared/CalendarContentHelper.cs").read_text()
source = (imap / "CompareArchive.cs").read_text()
source = source.replace("#:project bridge/", "#:project ../bridge/")
source = source.replace("using System.IO.Compression;",
                        "#define MAILARCHIVER_AUDIT\nusing System.IO.Compression;\n"
                        "using System.Globalization;\nusing System.Text.RegularExpressions;")
with tempfile.NamedTemporaryFile(mode="w", dir=imap / ".local", suffix=".cs", prefix="Audit") as f:
    f.write(source + "\n" + helper[helper.index("namespace MailArchiver"):])
    f.flush()
    subprocess.run(["dotnet", "run", "--file", f.name, "--", "--reference"], cwd=imap,
                   env=dict(os.environ, TZ="UTC", LANG="en_US.UTF-8"), check=True)
