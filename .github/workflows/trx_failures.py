"""把 .trx 測試結果裡失敗的測試印成 GitHub Actions 的 error annotation。"""
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}

for trx in Path(sys.argv[1]).rglob("*.trx"):
    for result in ET.parse(trx).getroot().iterfind(".//t:UnitTestResult", NS):
        if result.get("outcome") != "Failed":
            continue
        message = result.findtext(".//t:Message", "", NS).strip()
        stack = result.findtext(".//t:StackTrace", "", NS).strip().splitlines()[:3]
        text = " | ".join([message, *[line.strip() for line in stack]]).replace("%", "%25").replace("\r", "").replace("\n", "%0A")
        print(f"::error title={result.get('testName')}::{text[:2000]}")
