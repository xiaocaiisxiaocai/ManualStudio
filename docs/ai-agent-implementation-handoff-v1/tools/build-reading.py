"""Regenerate the local HTML reading edition from this package's canonical files.
After intentionally changing a package, regenerate its SHA256 manifest separately.
This utility never touches product code or source documents.
"""
from pathlib import Path
import html
import json
import re
import sys

sys.stdout.reconfigure(encoding="utf-8")
root = Path(__file__).resolve().parents[1]


def load(name):
    return json.loads((root / name).read_text(encoding="utf-8"))


def text(value):
    return html.escape(str(value))


def rich(value):
    return re.sub(r"https://[^\s<]+", lambda m: '<a href="' + m.group(0) + '">' + m.group(0) + '</a>', text(value))


def paragraphs(value):
    result = []
    for group in re.split(r"\n\s*\n", value.strip()):
        if not group:
            continue
        lines = group.splitlines()
        if all(line.startswith("- ") for line in lines):
            result.append("<ul>" + "".join("<li>" + rich(line[2:]) + "</li>" for line in lines) + "</ul>")
        else:
            result.append("<p>" + "<br>".join(rich(line) for line in lines) + "</p>")
    return "".join(result)


plan = (root / "01-IMPLEMENTATION-PLAN.txt").read_text(encoding="utf-8")
sections = [(m.start(), m.end(), m.group(1)) for m in re.finditer(r"^【([^】]+)】\s*$", plan, re.M)]
body = []
for index, (start, end, title) in enumerate(sections):
    stop = sections[index + 1][0] if index + 1 < len(sections) else len(plan)
    body.append(f'<section id="p{index}"><h2>{text(title)}</h2>{paragraphs(plan[end:stop])}</section>')
nav = "".join(f'<a href="#p{i}">{text(title)}</a>' for i, (_, _, title) in enumerate(sections))
tasks = load("02-TASKS.json")["tasks"]
cases = load("03-ACCEPTANCE.json")["cases"]
baseline = load("05-BASELINE-FILES.json")["files"]
schemas = list((root / "contracts").glob("*.schema.json"))
examples = list((root / "examples").glob("*.json"))
task_rows = "".join("<tr>" + "".join("<td>" + text(value) + "</td>" for value in
    [task["id"], task["title"] + ("（可选）" if not task["mandatory"] else ""), ", ".join(task["dependsOn"]) or "—",
     "；".join(task["deliverables"]), task["completion"]]) + "</tr>" for task in tasks)
case_rows = "".join("<tr>" + "".join("<td>" + text(value) + "</td>" for value in
    [case["id"], case["task"] + " / " + case["layer"], case["setup"], case["action"],
     case["expected"] + ("（可选增强）" if not case["mandatory"] else "")]) + "</tr>" for case in cases)
contracts = (root / "06-APPLICATION-CONTRACTS.txt").read_text(encoding="utf-8")
schema_links = "".join(f'<a href="contracts/{s.name}">{text(s.name)}</a>' for s in sorted(schemas))
css = '''*{box-sizing:border-box}body{margin:0;background:#f3f6f8;color:#20343e;font:16px/1.85 "Microsoft YaHei","Segoe UI",sans-serif}
main{max-width:1200px;margin:auto;padding:40px 28px 80px}header{border-top:6px solid #166b73;padding:24px 0}h1{font-size:32px;line-height:1.4}
h2{font-size:23px;margin:0 0 16px}p{margin:12px 0}.meta{font-size:14px;color:#5c7381}.badge{background:#e5f3ed;color:#25684e;padding:6px 10px;border-radius:4px}
.stats{display:grid;grid-template-columns:repeat(4,1fr);gap:12px;margin:22px 0}.stats div,section{background:white;border:1px solid #dce5e8;border-radius:8px;padding:22px}
.stats b{display:block;font-size:29px;color:#166b73}.stats span{font-size:13px}section{margin:20px 0;scroll-margin-top:15px}
nav{display:grid;grid-template-columns:repeat(3,1fr);gap:6px 18px;padding:18px;background:#eaf2f4;font-size:14px}a{color:#146a74;text-decoration:none}a:hover{text-decoration:underline}
table{width:100%;border-collapse:collapse;font-size:13px}th,td{text-align:left;vertical-align:top;border-bottom:1px solid #dce5e8;padding:11px 9px}th{background:#edf4f5}td:first-child{white-space:nowrap;font-weight:bold}
pre{font:14px/1.85 Consolas,"Microsoft YaHei",monospace;white-space:pre-wrap;overflow-wrap:anywhere;background:#f5f7f8;padding:18px}input{width:100%;padding:12px;border:1px solid #bacbd2;border-radius:5px;margin:10px 0 18px;font:inherit}
li{margin:7px 0}.links{display:flex;flex-wrap:wrap;gap:12px 22px}footer{font-size:13px;color:#5c7381}
@media(max-width:780px){main{padding:20px 12px}h1{font-size:27px}.stats{grid-template-columns:1fr 1fr}nav{grid-template-columns:1fr}section{padding:18px}table{display:block;overflow:auto}}
@media print{body{background:white}main{padding:0}nav,input,.links{display:none}section{border:0;padding:18px 0}.stats,table tr{break-inside:avoid}}'''
page = f'''<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>ManualStudio AI Agent 实施计划</title><style>{css}</style></head><body><main><header>
<p class="meta">实施交接包 v1.0 · 2026-11-02 · America/Los_Angeles</p><h1>ManualStudio AI 自动制册<br>详细实施与验收计划</h1>
<span class="badge">供其他开发软件实施 · 不是已实现功能清单</span><p>目标：提供资料 → AI 自动完成制册 → 一次集中 Review → 确认并取得 Word。</p>
<div class="links"><a href="00-START-HERE.txt">实施工具入口</a><a href="01-IMPLEMENTATION-PLAN.txt">复制主计划</a><a href="06-APPLICATION-CONTRACTS.txt">应用接口细化</a><a href="02-TASKS.json">任务 JSON</a><a href="03-ACCEPTANCE.json">验收 JSON</a></div></header>
<div class="stats"><div><b>{len(tasks)}</b><span>实施任务（含1项可选增强）</span></div><div><b>{len(cases)}</b><span>具体验收场景</span></div><div><b>{len(schemas)}</b><span>JSON契约及{len(examples)}个正反示例</span></div><div><b>{len(baseline)}</b><span>项目基线文件哈希</span></div></div>
<nav>{nav}<a href="#task-matrix">任务依赖总表</a><a href="#acceptance">验收总表</a><a href="#contracts">接口细化</a></nav>
{''.join(body)}
<section id="task-matrix"><h2>任务依赖总表</h2><table><thead><tr><th>ID</th><th>任务</th><th>依赖</th><th>交付物</th><th>完成条件</th></tr></thead><tbody>{task_rows}</tbody></table></section>
<section id="acceptance"><h2>验收总表</h2><p>按任务ID、关键词或测试层次筛选。Skipped / NotRun 不等于通过；真实服务与人工视觉条件分别列在 JSON 中。</p>
<input id="case-search" type="search" placeholder="筛选，例如：AC-P、HMI、崩溃、Review"><table><thead><tr><th>ID</th><th>任务 / 层次</th><th>前提</th><th>动作</th><th>预期结果</th></tr></thead><tbody>{case_rows}</tbody></table></section>
<section id="contracts"><h2>应用接口细化</h2><p>自定义应用接口草案，不是框架SDK现成API。</p><pre>{text(contracts)}</pre><div class="links">{schema_links}</div></section>
<footer>本阅读版由同包主计划、任务和验收JSON生成。产品改造均待实施。原手册、密钥、数据库与程序二进制未包含在本包。</footer></main>
<script>document.getElementById("case-search").addEventListener("input",function(){{const q=this.value.toLocaleLowerCase();document.querySelectorAll("#acceptance tbody tr").forEach(r=>r.hidden=!r.textContent.toLocaleLowerCase().includes(q));}});</script></body></html>'''
(root / "READING.html").write_text(page, encoding="utf-8", newline="\n")
print(json.dumps({"readingGenerated": True, "sections": len(sections), "tasks": len(tasks), "cases": len(cases), "schemas": len(schemas), "examples": len(examples)}, ensure_ascii=False))
