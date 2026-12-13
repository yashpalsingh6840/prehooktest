# Client gap backlog (collected from the client's UI screenshots, 2026-12-13)

Rule: collect here, build together once the list is complete. Each item says what is known and what is still needed.
Portfolio: 56 packages (`SSIS_ProdProc1`), 5 generatable at the first screenshot, 101 blocking Tier-3 gaps.

## Check first: results from an OLD ssisx.exe
Several screenshots showed messages the current source no longer produces. Re-run Generate with a rebuilt exe
(and clear any saved ssisx path in the UI Settings) before treating these as open:
- Flat File Destination "literal Header property set -- not supported yet" (GoalAsset, 7x)
- Aggregate "has no GroupBy column" (N600CashFlow, 5x)
- Conditional Split output "does not connect to anything downstream" (N600CashFlow, BPSA_AccountsAssociatedWithGoals, 9x)
- Conditional Split branch "passes through Data Conversion" (ImportDrip)
- "could not resolve the target connection manager's auth mode" shown as blocking (DSAstExport, 17x)
- package configuration override "not applied" (6x), "executable type not supported by this planner" (5x)

## Built (uncommitted)
- **Conditional Split nested behind a Multicast output** (BPSA_AccountsAssociatedWithGoals, "Export Data from DB"):
  planner expands the nested split into leaf branches, new Etl.Core `RoutedBranch`, fixture
  `SyntheticMulticastSplit.dtsx`, matched real dtexec row for row.

## Open: need the real shape before building
1. **BPSABalances: Conditional Split case 'Remove Footer value'**, "unsupported expression shape: FunctionCall".
   Translator supports only ISNULL, UPPER, TRIM, SUBSTRING, FINDSTRING, DATEDIFF, DATEADD in conditions.
   NEED: the case's FriendlyExpression text (and whether other packages have a footer-removal split).
   Candidates already oracle-verified in Ssis.Runtime.Expressions: LEN, LEFT, RIGHT, LOWER, LTRIM, RTRIM, REPLACE.
2. **MODCashFlow, "GetCashFlowRowCount"**: Data Flow Task with no OLE DB/ADO NET/Flat File Destination or OLE DB Command.
   Probably Source -> Row Count (variable) with no sink. NEED: the component chain.
3. **MODCashFlow, "Write practise account data to Mod"**: Aggregate and Multicast in one flow with no Lookup
   (plain Multicast + Aggregate). Currently a deliberate blocking gap (was silently mis-generating).
   NEED: topology (which Multicast branch goes through the Aggregate, what the other branches do, the Aggregate's
   group-by/aggregation types).
4. From the portfolio summary, still unexplained: Data Conversion "to target type '_'" (5x, one package; NEED the type),
   Conditional Split output passing through another component type (4x; NEED the component),
   precedence constraint "fires whenever its expression is true" (2x+2x; NEED expression and EvalOp/Value),
   "destination has no OpenRowset -- cannot derive an entity name for a SQL-command destination" (2x, 2 packages),
   "no Data Flow Task could be planned" (20x; often a knock-on of another gap in the package).

5. **N600CashFlow, Conditional Split case 'DataLine'**: `SUBSTRING([Column 0],1,3) != "***"` fails to PARSE,
   "unexpected character '[' at position 10". The expression parser (Ssis.Runtime.Expressions) does not accept
   SSIS bracketed identifiers (`[Column 0]`, a column name with a space). Concrete, no more evidence needed.
   Likely the same family as item 1 (footer removal is typically `SUBSTRING([Column 0],1,3)`-style on a flat file's
   "Column 0"), so re-check item 1 after this. Fix site: Parser/tokenizer in Ssis.Runtime.Expressions (add `[...]`
   identifier), then make sure ExpressionTranslator/RouterEmitter resolve the reference by the raw name "Column 0"
   and emit the sanitized property (`Column0`). Needs an oracle-corpus row or two against real SSIS for a bracketed name.
6. **N600CashFlow, "Write CashFlow to MOD output"**: the same plain Multicast + Aggregate (no Lookup) shape as item 3.
   Two packages now show it (MODCashFlow, N600CashFlow), so it is no longer a one-off.

7. **SecurityClassification: Conditional Split branch -> Script Component -> destination.** Split
   'Removing Footer and any Invalid rows', output 'Valid Data rows' "passes through 'Script Component'
   (Microsoft.ManagedComponentHost) before reaching a destination". Identifies item 4's "Conditional Split output
   passing through another component type (4x)" as at least partly a Script Component on a split branch.
   Idea: let ResolveBranch walk through a Script Component on a Conditional Split branch and reuse the existing
   Script Component column seam (Tier 2, AI-fillable), as already done for a Flat File Source error output.
   NEED: whether the Script Component adds columns or only filters/changes values, and whether it is sync (1 in /
   1 out); the other 3 packages with this gap, to see if they are also Script Components.

8. **WM_CrossRef: Conditional Split case 'Discard when Empty Rows'**, "unsupported expression shape: FunctionCall".
   Same family as item 1 ('Remove Footer value'): a split condition using a function the translator lacks.
   "Empty rows" suggests LEN(x) == 0, TRIM(x) == "" or ISNULL on a trimmed value. NEED: the case's FriendlyExpression
   text. Items 1 and 8 together (footer + empty-row splits) look like a recurring flat-file cleanup pattern.

9. **WM_wmmcslog: 'Discard when Empty Rows'** (the same case name as item 8): the real expression is
   `LEN(TRIM([Full Rows of wmmcs.log in a single column])) < 2`. This settles the family: it needs
   (a) LEN in the translator (oracle-verified already) and (b) bracketed column names in the parser (item 5).
   Items 1, 5 and 8 are very likely all this same pair, so one fix (LEN + `[...]` identifiers, plus LEFT/RIGHT/LTRIM/
   RTRIM/LOWER for the footer-removal variants) should clear them. Still send the 'Remove Footer value' text to confirm.
10. **MarginReport, 'CA Symbol' split -> 'Current Count' (Microsoft.RowCount) -> destination**: a Row Count in the MIDDLE
    of a Conditional Split branch. RowCount is only accepted today as a dead-end on a Multicast branch.
    Idea: treat a mid-chain RowCount as a pass-through hop (it never changes rows or columns) with a non-blocking
    advisory that the variable it writes is not reproduced. NEED: confirm the variable it writes is not read later.
11. **MarginReport, "Previous SecuirtyMarginRtate" Data Flow Task**: "no OLE DB/ADO NET/Flat File Destination or OLE DB
    Command found" (same shape as item 2, GetCashFlowRowCount). Two packages now. Probably Source -> Row Count
    (variable) with no sink. NEED: the component chain for either.

12. **SFReport, Derived Column columns C1 and C2 (DataFlowTaskRecord.C1/.C2)**: "unsupported expression shape: FunctionCall".
    Derived Column (not a split) using a function the translator lacks (same function family as items 1/8/9, so
    check LEN/LEFT/RIGHT/LTRIM/RTRIM/LOWER/REPLACE first). NEED: the two expressions' text.
13. **SFReport, C6: "referenced column 'ApplicationRcvd' has unmapped pipeline data type 'ui1'"**. Pipeline type `ui1`
    (DT_UI1, unsigned 1-byte) is not in SsisPipelineTypeMap (grep: no ui1/i1/ui2/ui4 anywhere in codegen). Concrete,
    small: map ui1 -> byte (and consider i1 -> sbyte, ui2 -> ushort, ui4 -> uint, ui8 handled as long) with EF/SQL
    type check (tinyint <-> byte). No more evidence needed, but add an end-to-end run against a tinyint column.

14. **PN6BRRSP, Derived Columns `NewPlanTypeEffective Date` and `AutoSwitch Date`** (temp_BroadridgeAFL):
    `(DT_DATE)(SUBSTRING(x,1,2) + "-" + SUBSTRING(x,3,2) + "-" + SUBSTRING(x,5,4))`, i.e. an 8-character MMDDYYYY text
    turned into a date. Parse error "expected Eof but found LParen" because `DT_DATE` is not a known cast type in
    Ssis.Runtime.Expressions (SsisTypes only has DT_DBDATE etc.), so `(DT_DATE)` is read as a grouping. Second column also
    uses the bracketed name `[AutoSwitch_Date ]` (item 5; note the trailing space inside the brackets).
    Needs: (a) DT_DATE in SsisType/parser/evaluator/translator, (b) the string -> date parse rule MEASURED against real SSIS
    with the oracle (does "MM-dd-yyyy" parse, what happens on an invalid or all-zero date, culture), (c) the destination column
    type. NEED from you: the destination column's SQL type (date / datetime / datetime2) and whether bad values (e.g. 00-00-0000)
    occur in the data.

15. **Unnamed package ("Data Flow Task 1")**: (a) the no-destination Data Flow Task again (items 2 and 11; third
    occurrence), and (b) Conditional Split case 'Line': `LEN([ADP currency code]) != 0 && SUBSTRING([ADP currency code],1,12)
    != "RECORDCOUNT="`: a trailer/footer filter. Needs the same two things as item 9: LEN in the translator and bracketed
    `[...]` names in the parser. Confirms footer removal is `LEN(...) != 0 && SUBSTRING(...) != "<marker>"`, all of which
    (LEN, SUBSTRING, !=, &&) is covered once LEN and bracketed names exist. NEED: the package name (the screenshot did not
    show it).

16. **PN6OPTDN, "Import File to Temp Table": Conditional Split output 'CallPutFilter' -> Row Count -> destination.**
    Second package with a Row Count in the middle of a split branch (item 10, MarginReport). Two packages now, so a
    mid-chain RowCount as a pass-through hop on a Conditional Split branch is worth building (rows/columns unchanged; a
    non-blocking advisory that the count variable is not reproduced). Still NEED: confirm the variable it writes is
    not read later in either package.
    PN6OPTDN real shape (from the package XML): Flat File Source -> Conditional Split; CallPutFilter -> Row Count
    (User::InvalidCallPutRowNum) -> OLE DB Destination 1; default -> Derived Column -> OLE DB Destination; AND the Derived
    Column's ERROR output -> Row Count 1 -> OLE DB Destination 2 (a second Row Count, on an error-redirect path: a separate
    shape, likely the next gap once the first is fixed). ANSWERED: User::InvalidCallPutRowNum (Int32, default 0) IS READ: a VB Script Task ("Script Task") lists
    ReadOnlyVariables = PackageName, StartTime, ExecutionInstanceGUID, InvalidCallPutRowNum, InvalidOtherRowNum (the second is
    presumably Row Count 1 on the Derived Column error path). So the counts must be REPRODUCED, not dropped.
    DESIGN: a Row Count (mid-chain or dead-end) must write its row count into PackageVariables (key "User::<name>", int)
    when its branch is flushed; the Script Task seam (Tier 2, already supported) then reads it via ctx.Variables. Needs an
    Etl.Core counting branch wrapper (like RoutedBranch) that counts rows and sets the variable on flush, plus seeding the
    variable default (0). Apply to the existing dead-end-RowCount discard on Multicast branches too: today it drops the count
    with only an advisory, which is wrong whenever the variable is read later (check that variable usage before discarding;
    the RBC case was verified unused, this one is not).

    MarginReport evidence (partial): one Data Flow Task named "Data Flow Task" holds two independent chains. Chain 1: Flat File
    Source (rate, cdn_symbol, both str 50) -> Conditional Split 'CA Symbol' (case 'CA Symbol' = `(LEN(rate) > 0) && (LEN(cdn_symbol) > 0)`,
    plain column names, so this one is just LEN) -> 'Current Count' (Row Count) -> destination. Chain 2: OLE DB Source
    'Previous SecuirtytMarginRtate' (OpenRowset [dbo].[SecurityMarginRate], 13 columns, connection DN6_wbData) -> (no destination found).
    STILL NEED: the <paths> of that Data Flow Task (what the OLE DB Source connects to) and the 'Current Count' VariableName.
    MarginReport FULL TOPOLOGY (from <paths>), one Data Flow Task "Data Flow Task", two independent chains:
    Chain 2 (settles items 2/11): OLE DB Source 'Previous SecuirtytMarginRtate' -> Row Count 'Previous Count' and NOTHING ELSE.
    A sink-less flow whose only job is counting rows into a variable: needs "read the source, count rows, set the variable".
    Chain 1: Flat File Source -> Multicast (4 outputs) -> FOUR Conditional Splits ('CA Symbol', 'US Symbol', 'International
    Symbol', 'Invalid Symbol', each one case + default):
      CA Symbol -> Derived Column 'cdn_symbol to exchangesymbollocal' -> Sort 'Sort and remove CA duplicates' -> Merge 'Merge CA and US' (input 1)
      US Symbol -> Derived Column 'us_symbol to exchangesymbollocal' -> Sort 'Sort and remove US duplicates' -> Merge 'Merge CA and US' (input 2)
      Merge CA and US -> Sort 'Sort' -> Merge 'Merge all' (input 1)
      International Symbol -> Sort 'Sort and remove duplicates' -> Merge 'Merge all' (input 2)
      Invalid Symbol -> case 'Case 1' -> Row Count 'Invalid Row Count' (dead end, no destination)
      Merge all -> Sort 'Remove Duplicates' -> Derived Column 'Add datetime' -> Row Count 'Current Count' -> OLE DB Destination
      'SecurityMarginRate_Temp'.
    That needs (a) Row Count variable write (mid-chain AND dead-end), (b) MORE THAN ONE Conditional Split behind a Multicast (the
    nested-split support built today allows exactly one), (c) Merge feeding Merge (a merge tree), (d) Sort with 'remove duplicates'
    (check the Sort's EliminateDuplicates property; dedupe semantics must be measured against dtexec), and (e) the LEN conditions.
    A large composed flow; build the independent pieces first and treat MarginReport itself as a stretch target.
    ANSWERED: Row Count variables are User::PreviousCount ('Previous Count'), User::CurrentCount ('Current Count'), User::InvalidRow
    ('Invalid Row Count'). Names suggest a later before/after comparison (Previous vs Current) and an invalid-row report.
    STILL NEED: whether anything reads User::PreviousCount / User::CurrentCount / User::InvalidRow (Script Task, Execute SQL,
    expression, precedence constraint). Previously asked: whether a Script Task reads them
    (as in PN6OPTDN); whether the Sorts have EliminateDuplicates = true.
17. **PointsOrderExportEIM, PointsTradeExportEIM, PointsTransferExportEIM (3 packages, identical shape)**:
    "Multicast output 'Multicast Output 1' on 'Multicast' passes through 'Multicast 1' (Microsoft.Multicast) before reaching a
    destination". A Multicast chained into a second Multicast. A Multicast only copies every row to every output, so a
    cascade is equivalent to ONE Multicast whose branches are the leaves of both: flatten it in the planner
    (ResolveBranch/PlanMulticast treat a downstream Multicast as a pass-through that contributes its own outputs as
    branches; dead-end/RowCount/discard handling unchanged). No new runtime type needed. Three real instances.
    NEED (to confirm): what the leaf outputs of 'Multicast 1' connect to (destinations of what kind, e.g. Flat File).

18. **RBCCWMTSPICAOBISDITRANCsv (11 gaps, 5 date columns: processing_dt, transaction_dt, trade_dt, trans_value_dt,
    expiration_dt)**: Flat File connection manager declares `DT_DATE`, the Flat File Source's own output overrides it to
    pipeline type `date`, and both are unmapped ("unmapped flat-file data type 'DT_DATE'", "'date' is unmapped").
    Same root as item 14: DT_DATE (SSIS date/time, OLE Automation) is not modelled anywhere in codegen. Needed here:
    `date` pipeline type and `DT_DATE` flat-file type -> a .NET type (DateTime), with the text -> date PARSE rule
    measured against real SSIS (a flat file's date text format and culture; empty / invalid values). One DT_DATE
    design (type map + CsvHelper converter + expression cast + SQL column mapping) should close 14 and 18 together.
    NEED: a few sample date strings from the file (the exact text format, e.g. 2024-01-31 or 20240131 or 01/31/2024)
    and the destination column SQL type.

19. **AccountInfoExport, "Header Row"**: OLE DB Source 'Header Row' (SqlCommand) feeds a Union All that maps its column
    `Header` to the union output column `AccountGroupData` (different names). The tool refuses: "honouring that needs the
    SELECT list aliased, and this tool never rewrites the author's own SQL". Probably a typical header-row + data-rows
    union (a literal `SELECT 'x' AS Header` unioned with the real rows). Idea: do not touch the SQL; read the source row by its
    own column names and let the Union row mapper rename (Header -> AccountGroupData), i.e. a projection between the source
    row type and the union row type. Check how UnionEmitter/MappedRowSource already map per-input columns before deciding.
    NEED: the SqlCommand text of 'Header Row' and the other Union input (is the other side a Flat File/SQL source?).

20. **CUVImport, two precedence constraints from 'Verify Import File is Current'** (-> 'Error - File is out of date' with
    `@[User::IsFileCurrent] == false`, -> 'Truncate Staging Table' with `@[User::IsFileCurrent] == true`):
    "expression unsupported expression shape: BoolLiteral". The guard translator has no boolean literal (SSIS `TRUE`/`FALSE`),
    so a plain `== true/false` test on a Boolean variable fails. The constraints themselves are the supported
    expression-only form; only the literal is missing. Concrete and small: translate BoolLiteral to `true`/`false`
    in the guard translator (and in ExpressionTranslator for completeness); check how the variable `Get<bool>` and the
    Boolean variable seed are emitted. No more evidence needed; verify end to end with a Boolean-variable fixture.
21. **PerformanceStaging (5 columns): Data Conversion to target type 'date' (CUVDate) and 'decimal' (CUV, MktValue, NetContrib,
    MktValueChg)** "not supported yet". `date` is DT_DATE (same missing type as items 14 and 18); `decimal` is DT_DECIMAL
    (distinct from DT_NUMERIC, already handled elsewhere). Both need the usual real-dtexec probe of the NULL-on-failure /
    rounding behaviour before adding a conversion helper. NEED: sample source text for the decimal columns (formats like
    "1,234.56", "(12.5)", trailing/leading spaces, empty) and the target scale; the same date samples as items 14/18.

22. **ImportTradeCount, column `TradeCount.Date`**: `(DT_DATE)(SUBSTRING(Date,1,4) + "-" + SUBSTRING(Date,5,2) + "-" +
    SUBSTRING(Date,7,2))`, an 8-character YYYYMMDD text rebuilt as `yyyy-MM-dd` and cast to DT_DATE. Same parse error as
    item 14 (`DT_DATE` unknown, "found LParen"). Useful evidence for the DT_DATE design: BOTH an ISO text (`yyyy-MM-dd`, this
    one) and an `MM-dd-yyyy` text (item 14) are cast, so the measured parse rule must cover both. DT_DATE now appears in
    items 14, 18, 21, 22 (four packages).

23. **MODReportDaily_DI, "MODFlatFile to StagingTable"**: "destination has no OpenRowset -- cannot derive an entity name for a
    SQL-command destination". An OLE DB Destination whose AccessMode is not a plain table (table-name-from-variable, or a
    SQL command), so there is no OpenRowset to name the entity after. Also seen earlier in the portfolio summary (2x, 2 packages).
    Idea: derive the entity name from the Data Flow Task name (as already done for a Flat File Destination) and take the
    table from the component's own properties/variable default. NEED: the destination's AccessMode and its
    OpenRowsetVariable / SqlCommand value (from the package JSON), and the variable's default value if it names the table.
24. **PracticeAccBalance, "Export Data from DB"**: Flat File Destination "connection manager column
    'tdys_trade_dt_amt_delta_cod' has no mapped input column -- not supported". A connection-manager column no input column is
    mapped to. Needs a real dtexec probe of what SSIS writes for an unmapped column (probably an empty value, delimited) and then
    emit that. No evidence needed from you; I can probe it. (Check whether the CM column name is just a longer/renamed version
    of a mapped one: 'tdys_trade_dt_amt_delta_cod' vs the source column names.)
25. **CPC2N600, "CPC File to N600"**: the destination 'OLE DB Destination' has class id `{4ADA7EAA-136C-4215-8098-D7A7C27FC0D1}`
    (a bare CLSID, not 'Microsoft.OLEDBDestination'), so it is "not translated" and the whole flow then reports "no destination
    found". Ssis.Extract.Dtsx/LegacyComponentIds.cs maps only three CLSIDs (Flat File Source/Destination, Lookup). This is almost
    certainly the legacy (older-SSIS) OLE DB Destination CLSID. Concrete: add it to LegacyComponentIds -> Microsoft.OLEDBDestination
    (verify the GUID against an older-SSIS package or a doc first; the OLE DB Source/others may have legacy GUIDs too: check the
    package JSON for other bare `{...}` class ids across the portfolio). NEED: any other `{GUID}` componentClassIDs in your
    packages (search for `componentClassID="{`).
26. **CPC2N600, encrypted connection manager secret 'wbDataManager'** (Missing Datum): already a handled decision gap, not a tool gap.

## Evidence collected with Get-GapDetails.ps1 (2026-12-13), by package
- **Row Count variables ARE READ** (all of them) by a Script Task: MarginReport (User::CurrentCount, InvalidRow, PreviousCount; InvalidRow also
  by a PropertyExpression on the Data Flow Task), PN6OPTDN (InvalidCallPutRowNum, InvalidOtherRowNum), MODCashFlow (CashFlowRowCount, read by a
  PROPERTY on the next Data Flow Task and used in a Derived Column: `(DT_I4)@[User::CashFlowRowCount]`). So Row Count MUST write its variable;
  a Derived Column must be able to read a package variable (`@[User::X]`).
- **Sorts in MarginReport: EliminateDuplicates=true on 5 of them** (dedupe on the sort key; semantics to be measured with dtexec).
- **Split conditions seen (functions needed): LEN only**, plus ==, !=, >, &&, ||: BPSABalances `LEN(branch_num) > 3`, DS_SecurityClassification
  `LEN(TRIM(SecurityClassRow)) > 20`, N600CashFlow `LEN([Column 0]) == 57` and `SUBSTRING([Column 0],1,3) != "***"`, MarginReport the LEN(...)
  cases. Plain-name conditions (PN6BRRSP `Client_ID == "REC"`, ImportTradeCount `Type == "A"`, PN6OPTDN `CallOrPut != "C" && CallOrPut != "P"`) already work.
  So the footer/empty-row family = LEN + bracketed `[Column 0]` names. LEFT/RIGHT/LOWER/LTRIM/RTRIM/REPLACE are NOT evidenced for conditions.
- **Derived Column functions seen:** RIGHT (N600CashFlow, MODCashFlow footers: `"**** FOOTER ****" + RIGHT("0000000000" + (DT_STR,10,1252)RowCount, 10)`),
  casts `(DT_STR,10,1252)`, `(DT_I4)`, `(DT_STR,3,1252)` (SFReport `((DT_STR,3,1252)ApplicationRcvd) == "0" ? "N" : "Y"`, on a ui1 column), and
  `RowCount` as a column name. SFReport headers literal "C1|C2|...".
- **DT_DATE patterns (3 packages, all text -> date by rebuilding a string):** ImportTradeCount `yyyy-MM-dd` from YYYYMMDD; PN6OPTDN `"20"+yy-MM-dd`
  from YYMMDD; PN6BRRSP `MM-dd-yyyy` from MMDDYYYY (two columns). All the Derived Column outputs are typed `date` (DT_DATE). Bad-value behaviour
  and destination SQL types still unknown.
- **Destinations: all plain OLE DB with a table name** (AccessMode 0 or 3) in these packages, so item 23 (no OpenRowset) is NOT these; MODReportDaily_DI
  printed NO destination at all: its Script Components are 'Script Component' (adds 38 output columns Column 1..38, i.e. a parsing step),
  'storing the rows in staging table' (adds 0 outputs: a script DESTINATION) and an ADO NET Source. So that package's "destination" is a script.
  STILL NEED: its wiring (run with -Wiring) to see what the planner mistook for a destination.
- **SecurityClassification (DS_SecurityClassification):** Script Component on the split branch adds 5 columns: AssetClassCode, RegionCode, CountryCode,
  AssetCategory, ADPSecurityCode (a column-adding transform: fits the existing Script Component column seam). Destination
  [dbo].[hc_DS_adpSecurityClassMapping_NEW].
- **CPC2N600 legacy GUIDs:** Flat File Source {D23FD76B...} (already mapped), OLE DB Destination {4ADA7EAA-136C-4215-8098-D7A7C27FC0D1} and Script Component
  {874F7595-FB5F-40FF-96AF-FBFF8250E3EF} (both unmapped). Likely the SSIS 2008 ids for OLE DB Destination / Script Component; VERIFY by the components'
  properties (OpenRowset/AccessMode for the destination, SourceCode for the script) before mapping.
- **Still missing:** MODCashFlow/N600CashFlow wiring (Multicast + Aggregate topology), SFReport C1/C2 (not among the printed expressions), AccountInfoExport
  SourceSql, PerformanceStaging decimal samples, date destination SQL types.

## Not tool gaps
- Tier-3 gaps have no fill mechanism by design. The Gaps page lists them; Apply Fills only covers fillable gaps.
