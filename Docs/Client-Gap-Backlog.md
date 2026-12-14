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

- **First batch (2026-12-13), built and verified; all uncommitted:**
  * Expression parser/translator: bracketed `[Column 0]` and qualified `[Component].Column` names (qualifier is carried but
    resolution is by column name); LEN, LEFT, RIGHT, REPLACE; `(DT_I4)` over integral operands; `(DT_STR/WSTR,n[,cp])` over
    integral expressions; integer `-`; TRUE/FALSE literals in guards/conditions; pipeline types ui1/i1/ui2/ui4/ui8 now map in
    expressions (ui1 -> I2 etc.). Unit tests in ExpressionTranslatorTests.
  * AdoNetSupport.NormalizeTableName accepts bare `T` (schema defaults to dbo, stated assumption), `schema.T`, `[s].[T]`,
    `"s"."T"`; 3-part names stay a gap.
  * Row Count variable WRITES on Conditional Split / Multicast branches (mid-chain and dead-end): new Etl.Core
    `CountingBranch`; dead-end count branches are emitted as `CountingBranch(DiscardBranch)`. Lookup-then-Aggregate composed flows
    still do NOT reproduce a Multicast count branch (non-blocking advisory says so).
  * Chained Multicast flattened (root Multicast chosen; inner leaves added). Fixture SyntheticMulticastChainCount.dtsx matched real
    dtexec (B1=B2=4 rows) and the generated exe (CountDead=4, CountMid=4 read by a ported Script Task).
  * Sink-less `Source -> Row Count` flow: new Etl.Core `DrainStep` (reuses ProgramOleDbCommandStep with DrainOnly). Fixture
    SyntheticSourceRowCount.dtsx: dtexec success, generated exe wrote SrcCount=4.
  * Union All column rename: an OLE DB SqlCommand side is wrapped as a derived table (`SELECT [a] AS [b] FROM (<author SQL>) AS s`);
    author SQL stays verbatim; unwrappable SQL (ORDER BY, ';', comments, INTO, FOR XML, OPTION) stays a blocking gap. Fixture
    SyntheticUnionRenameAlias.dtsx run through the generated exe only (the object-model Union fixtures do not load in dtexec).
  * NOT done from the batch: item 3 legacy GUIDs (no package on this machine to verify properties; need the component
    properties for {4ADA7EAA...} and {874F7595...}); `@[User::X]`/`@[System::X]` in a Derived Column (needs PackageVariables plumbed
    into transforms; no package it unblocks alone); DT_STR numeric cast of a `ui1` *column reference* is covered by the integral rule.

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
- **Wiring results (2nd Get-GapDetails run):**
  * MODReportDaily_DI: DFT 1 = Flat File Source 'MOD Flat File' -> Script Component (adds Column 1..38; in 'Input 0' / out 'Output 0': a line-parsing
    transform) -> 'storing the rows in staging table' = an ADO NET DESTINATION (input named 'ADO NET Destination Input', not a script: the
    Script Component listing in the tool was just ManagedComponentHost). DFT 2 = ADO NET Source 'staging table from wbdata' -> Flat File Destination.
    The gap "destination has no OpenRowset" is the ADO NET Destination (SQL-command/table setting unknown). STILL NEED: that component's settings
    (TableOrViewName / SqlCommand / UseBulkInsertWhenPossible); Get-GapDetails now prints them for managed components.
  * MODCashFlow 'GetCashFlowRowCount': Flat File Source -> Row Count (CashFlowRowCount), nothing else: a sink-less flow over a FLAT FILE (items 2/11/15
    also cover an OLE DB source: both need "read, count, set variable").
  * MODCashFlow 'Write practise account data to Mod' and N600CashFlow 'Write CashFlow to MOD output' (SAME shape): OLE DB Source -> Multicast;
    output 1 -> Derived Column -> Union All (input 1); output 2 -> Aggregate (no GroupBy, row count) -> Derived Column 1 (footer line) -> Union All
    (input 2); Union All -> Sort (EliminateDuplicates=false, by SortOrder) -> Flat File Destination. It is a header/detail/FOOTER export: detail rows
    plus ONE aggregate-derived footer row. Footer (MODCashFlow): "**** FOOTER ****" + RIGHT("0000000000" + (DT_STR,10,1252)((DT_I4)RowCount +
    (DT_I4)@[User::CashFlowRowCount]),10); (N600CashFlow, no variable): ... (DT_STR,10,1252)RowCount ...
    DESIGN NOTE: a Multicast whose branches CONVERGE needs the source read ONCE and shared (a buffering tee source in Etl.Core giving one
    IRowSource per Multicast output), then the existing Union/Aggregate/Derived-Column machinery composes over those sources. Needs: Aggregate with no
    GroupBy (already built, emitWhenEmpty), Union All with computed branches, RIGHT, DT_STR/DT_I4 casts, variable read in an expression.
  * N600CashFlow 'Load Client link data to DB': Flat File Source -> Conditional Split; DataLine -> Derived Column -> OLE DB Destination; HeaderLine -> Flat
    File Destination; default output unconnected (a discard, already handled). Needs only LEN + bracketed names + the header-line Flat File Destination.
  * SFReport: ADO NET Source (8 columns incl. ApplicationRcvd ui1) -> Derived Column (headers literal; AppReceivedString) -> Flat File Destination.
    C1/C2 expressions still not visible (script now falls back to the lineage-form Expression); C6 = the ui1 column.
- **3rd Get-GapDetails run (2026-12-13):**
  * **PerformanceStaging is a TABLE; its package is CUVImport** (same package as item 20, the IsFileCurrent constraints). CUVImport: Derived Column
    'Reformat CUVDate'.ReformattedCUVDate = `SUBSTRING(CUVDate,1,4) + "-" + SUBSTRING(CUVDate,5,2) + "-" + SUBSTRING(CUVDate,7,2)` (YYYYMMDD -> yyyy-MM-dd text),
    then Data Conversion 'Parse incoming data types' converts: UnitTypeId:str, UnitId:str, CUVType:str, CUVValue:decimal, MktValue:decimal, NetContrib:decimal,
    MktValueChg:decimal, LineNumber:i4, CUVDate:date. Three error-detail Derived Column sets feed [dbo].[ErrorDetail] (Data Conversion ERROR OUTPUT redirect) and
    'Validate CUV value' splits on `[Parse incoming data types].CUVValue < 0`. NEW expression needs found here: (a) QUALIFIED column references
    `[Component].Column` (also WM `[EMPLOYEE_Q2 Source].ID`), (b) variables in a Derived Column: user `@[User::AuditId]`, `@[User::JobName]` and SYSTEM
    `@[System::StartTime]` (typed date), (c) `"|"`-joined concatenations of mixed str/decimal columns. A Script Component 'Generate Line Numbers' adds LineNumber
    (existing script-column seam). Data Conversion error redirect + decimal scale: not yet known (decimal precision/scale of the converted columns not printed).
  * **AccountInfoExport**: source SQL for 'Header Row' is a SINGLE LITERAL HEADER ROW, no column dependence:
    `Select '**** HEADER ****'+'OBIS'+ space(6) + CONVERT(VARCHAR,GETDATE(),112) + substring(CONVERT(VARCHAR,GETDATE(),121),12,2) + ... + space(80)+'ALL'+space(87)+'0001' as Header`.
    Its Union All maps column `Header` -> union output `AccountGroupData` (item 19). Same flow: Row Count 'Data Row Counter' -> User::RowCounter, READ by a property on
    the next Data Flow Task 'Add Footer to File'; Sort 'Distinct' EliminateDuplicates=true; Script Component 'Footer Row' adds 1 column (Footer). Another header/detail/footer export.
    The 'Header Row' SQL is run as-is; the fix for item 19 is the union-side rename, not rewriting this SQL.
  * Input data files for PN6OPTDN / PN6BRRSP / ImportTradeCount / CUVImport are on other machines (D:\OBIS\..., G:\inputdata\..., C:\Temp\...), so no sample data lines.
    Date text patterns are already known from the expressions; decimal text format for CUVImport (plain `1234.56` vs thousands separators/parentheses) NOT known.
  * **MODReportDaily_DI ADO NET Destination settings**: the run used the OLD Get-GapDetails (no 'MANAGED COMPONENT' lines), so still missing; read them by hand
    in the XML: component 'storing the rows in staging table' -> properties TableOrViewName, SqlCommand, UseBulkInsertWhenPossible.
  * **SFReport C1/C2**: still no expression found; only `headers` ("C1|C2|...|C8" literal) and `AppReceivedString`. 'DataFlowTaskRecord.C1/.C2' are likely the
    Flat File Destination's columns; their source expression is not among the printed ones. NEED: search the SFReport XML/package JSON for `name="C1"`.
- **ROOT CAUSE FOUND for item 23 (MODReportDaily_DI "destination has no OpenRowset"):** the ADO NET Destination 'storing the rows in staging table' has
  TableOrViewName = `StagingTableforMODFlatFile` (bare, unquoted, no schema), UseBulkInsertWhenPossible = true, connection manager `wbdata`.
  AdoNetSupport.NormalizeTableName only accepts the two-part double-quoted form `"schema"."table"` and returns null for anything else, so a plain name gives
  "no OpenRowset". CONCRETE FIX: accept every spelling of an ADO NET table name: bare `T`, `schema.T`, `[schema].[T]`, `"schema"."T"` (per-part strip of []/"),
  defaulting the schema to dbo for a one-part name (state the dbo assumption). Applies to ADO NET Source TableOrViewName too (same helper). The flow itself is:
  Flat File Source 'MOD Flat File' -> Script Component (parses a line into Column..Column 38) -> ADO NET Destination mapping those columns BY NAME to external
  columns with SPACES (InternetID, Program, 'Client Type CAT', 'Single Quote Count For CAT', 'Chain Count For CAT', ...): identifier sanitization already covers the names;
  the Script Component column seam covers the parse. No more evidence needed for this item.
- **SFReport output connection manager (Flat File, Delimited):** columns C1..C8, delimiter `|`, ColumnNamesInFirstDataRow=True, text qualifier `<none>`
  (TextQualified="True" per column), HeaderRowDelimiter CRLF, RowDelimiter empty (carried by the last column), C1 = DT_WSTR (130) MaximumWidth 200, C2..C8 =
  DT_STR (129). So the destination writes a header row of C1..C8 and the Derived Column 'headers' emits the literal "C1|C2|...|C8" -- the gaps
  'DataFlowTaskRecord.C1/.C2 unsupported expression shape: FunctionCall' come from whatever feeds C1/C2. STILL NEED: the Flat File Destination's input
  column mapped to ExternalColumns[C1] and [C2] (its lineageId names the source column/expression).
- **SFReport C1/C2 RESOLVED (item 12):** the Derived Column does IN-PLACE masking of two ADO NET Source columns (inputColumn usageType="readWrite", so
  the expression lives on the input column): AccountNumber = `REPLACE(AccountNumber,LEFT(AccountNumber,6),"XXXXXX")` and ctUserID =
  `REPLACE(ctUserID,LEFT(ctUserID,4),"XXXX")` (these are the output file columns C1/C2). Needs REPLACE and LEFT in the translator (both oracle-verified in
  Ssis.Runtime.Expressions) and the in-place readWrite path (already supported since 2026-09). Other outputs: `headers` (literal, wstr 23) and `AppReceivedString`
  = `((DT_STR,3,1252)ApplicationRcvd) == "0" ? "N" : "Y"` over a `ui1` column (item 13: needs ui1 mapped AND a DT_STR cast of a numeric, rendered as its decimal text).
  FUNCTION LIST NOW EVIDENCED: LEN, RIGHT, LEFT, REPLACE (+ SUBSTRING/TRIM/UPPER/FINDSTRING already), casts DT_STR(n,1252)/DT_I4/DT_DATE.
- **Still missing:** MODCashFlow/N600CashFlow wiring (Multicast + Aggregate topology), SFReport C1/C2 (not among the printed expressions), AccountInfoExport
  SourceSql, PerformanceStaging decimal samples, date destination SQL types.

## Not tool gaps
- Tier-3 gaps have no fill mechanism by design. The Gaps page lists them; Apply Fills only covers fillable gaps.


## Second batch (2026-12-14)

### Built and verified
* **`@[User::X]` / `@[System::StartTime]` in a Derived Column.** `RowContext.Variables` (set by the steps from `LoadContext.Variables`, which the
  generated package class sets to its `packageVariables`). A Derived Column reads `ctx.Variables!.GetRequired<T>("User::X")`; `System::StartTime`
  maps to `ctx.LoadedAtLocal`. Every referenced `User::` variable is seeded with its design-time default (planner `derivedColumnSeeds`). Starter
  transform tests seed only the variables the transform's own expressions reference. Fixture `SyntheticDerivedVariable.dtsx`: real dtexec and the
  generated exe both give `ACME-Alice / 101 / <start time>` for the 3 seeded rows. Other `System::` variables are still a gap.
* **Standalone Sort with EliminateDuplicates=true** now raises a blocking gap (it used to be silently treated as a plain sort and kept duplicates).
  A Sort over a nested Union already handled distinct and is unchanged. Real distinct support is NOT built.

### DT_DATE measured (real SSIS evaluator via the oracle `--probe` mode, and real dtexec for Data Conversion). Machine culture: en-US. NOT yet built.
* Expression `(DT_DATE)"text"` and Data Conversion to DT_DATE use the SAME parse rule. OK: `2020-01-15`, `01-15-2020`, `01/15/2020`, `2020/01/15`,
  `2020-1-5`, `20-01-15` (= 2020-01-15), `12/31/2020`, whitespace-padded, and with a time (`2020-01-15 13:45:10`; time of day is kept).
  `05-06-2020` = May 6 (month first, en-US). ERRORS: `20200115` (no separators), empty string, month 13, `2020-02-30`, `0000-00-00`, `abc`.
  `0001-01-01` parses as **2001-01-01** (year 1 is read as a two-digit year); `1899-12-30` is the zero date (displays as a bare time).
* In an EXPRESSION an unparsable value is a hard evaluation error; in a Data Conversion (IgnoreFailure) it yields NULL and the row survives
  (13 of 13 rows landed; `20200115`, `''`, `2020-02-30`, `abc` -> NULL; NULL -> NULL) -- same convention as DT_I4/DT_R8/DT_DBTIMESTAMP.
* DT_DATE keeps the time (a DT_DBDATE cast drops it). `(DT_WSTR)` of a DT_DATE is culture-formatted (`1/15/2020`, `1/15/2020 1:45:10 PM`).
* **Culture risk:** the parse follows the machine locale, so `MM-dd-yyyy` vs `dd-MM-yyyy` is ambiguous when both parts are <= 12. A generated
  parser must pin the order (the evidenced packages all use month-first or ISO). Needs a decision before building.
* To build DT_DATE (items 14, 18, 21, 22): type in SsisType/parser/evaluator/translator, pipeline type `date` and flat-file `DT_DATE` -> DateTime,
  Data Conversion `date` target. Probe fixture + tables: `SyntheticDataConversionDate.dtsx`, `synthetic-data-conversion-date-tables.sql`.
