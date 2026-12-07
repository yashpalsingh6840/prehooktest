---
mode: agent
description: Independently review one package's AI-written fills against its review packet. Read-only; writes findings only.
---
Inputs: out folder (default .\out), package (required, one name), packet = <out>\review\<Package>.review-packet.md.

Setup rules (these are the point of the review):
 - Run this review in a DIFFERENT session and, where you can choose, a DIFFERENT model from the one that wrote the fills.
   If you cannot tell which model wrote them, say so in the report.
 - Read ONLY the review packet. Do not open the fills, the generated code, the .dtsx or the gap packets; the packet is
   the whole review input by design. If the packet is missing, stop and say so.
 - Never edit code, fills, tests, claims or any file other than the two review outputs below.

For every checklist item and every hazard listed in the packet, decide exactly one of:
 - OK: the packet shows the item is satisfied (quote the packet line in one short phrase).
 - Finding: the packet shows a problem, or the packet does not contain enough evidence to say the item is satisfied.

Severity for a Finding:
 - High: a likely data difference versus SSIS, a security issue (credentials, secrets, injection, data exposure), or a
   Linux failure (a Windows-only API, a drive letter, a backslash path, Microsoft.Win32, System.Data.OleDb).
 - Medium: a correctness or maintainability risk that is not a likely data difference.
 - Low: style, naming or documentation.

Write two files into <out>\review\ (create the folder if missing; overwrite only these two files):

1. <Package>.review.md, human-readable: one line per checklist item and hazard (OK or Finding), then a short
   "Findings" section that repeats each finding with its id.

2. <Package>.review.json, exactly this shape and nothing else:
   { "findings": [ { "id": "R1", "severity": "High|Medium|Low", "file": "...", "evidence": "...", "suggestion": "..." } ] }
   - ids are R1, R2, ... in the order you wrote them.
   - "file" is the generated or fill path the packet names; use "" if none applies.
   - "evidence" quotes the packet; "suggestion" is one concrete change a human could make.
   - An empty review is { "findings": [] }. Never omit the file.

Final reply: the number of High, Medium and Low findings, the two file paths, and one line naming the model/session
you ran in. A human then decides each High finding: fixes it, or records an acceptance in
<fills>\<Package>\review-ack.json as { "R1": { "decision": "fixed|accepted", "by": "...", "reason": "..." } }.
Run-Pipeline.ps1 -RequireReviewAck blocks the pipeline until every High finding has such an entry.
