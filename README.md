# Task Automation Utility Suite (C# + Python)

A toolkit for the repetitive parts of daily operations work: sorting incoming
files, finding duplicates, validating CSV data against rules, exporting
reports, archiving, and running all of it as a scheduled batch with
dependencies, retries and a run history.

**My role:** Software Developer

## The two halves

**`autokit` (Python)** does the file and data work. Each command is
configurable with a JSON rule file, prints a one-line JSON summary, and uses
exit codes a scheduler can act on (0 ok, 1 ran but found a problem, 2 bad
input).

| Command | Does |
|---|---|
| `organise` | sorts an inbox into folders by glob rules, with placeholders such as `{name_date:%Y/%m}` and `{mtime:%Y-%m}`; dry run unless `--apply`; same-name files get a suffix, identical files are reported as duplicates and left alone |
| `dupes` | finds identical files: groups by size, hashes (SHA-256) only same-size files; `--delete` keeps the oldest |
| `archive` | zips files older than N days, checks the zip, then deletes the originals |
| `validate` | checks CSVs against a rule set (required, type, date format, min/max, regex, allowed values, uniqueness across all files, lookups in a reference file), splits rows into accepted and rejected files with reasons, writes an Excel/HTML/CSV report, fails above a reject-rate limit |
| `report` | daily orders, units and revenue from the accepted rows, to Excel/HTML/CSV |
| `sample` | generates a synthetic inbox (order files with injected mistakes, documents, duplicates, old files) |

**`taskrunner` (C#/.NET)** runs jobs: JSON files of steps that are either
external commands (usually `autokit`) or built-in tasks (`hash-manifest`,
`verify-manifest`, `zip`, `cleanup`). It plans steps by dependency, runs
independent ones in parallel, retries failures with exponential backoff, kills
steps that time out, skips everything downstream of a failure while other
branches continue, and appends every run to a JSON-lines history.
Job format: [`docs/job-files.md`](docs/job-files.md).

## Run it

Python 3.9+ (openpyxl only for Excel output, pytest for tests) and the .NET 10 SDK.

```bash
python -m pytest -q                      # Python tests
dotnet test dotnet/TaskRunner.sln        # .NET tests

# the example jobs, from the repository root
dotnet run --project dotnet/TaskRunner.Cli -- plan jobs/daily-orders.json
dotnet run --project dotnet/TaskRunner.Cli -- run jobs/daily-orders.json
dotnet run --project dotnet/TaskRunner.Cli -- run jobs/housekeeping.json
dotnet run --project dotnet/TaskRunner.Cli -- history

# or the Python tools on their own
python -m autokit sample --out work
python -m autokit validate "work/inbox/orders_*.csv" --rules config/orders.rules.json --base work \
    --good work/valid --bad work/rejected --report work/out/validation.xlsx
python -m autokit organise --source work/inbox --dest work/sorted          # dry run
```

`jobs/daily-orders.json` builds the inbox, then in parallel finds duplicates
and validates orders, then exports the orders report and sorts the inbox,
fingerprints the sorted files, and zips the day's reports. `jobs/housekeeping.json`
checks the sorted folders against that fingerprint, archives old files,
re-fingerprints, and clears old rejects.

The .NET tests use xUnit. There was no network access on the machine this was
built on, so the packages were restored from the local NuGet cache
(`dotnet restore dotnet/TaskRunner.sln --source %USERPROFILE%\.nuget\packages`);
elsewhere `dotnet test` gets them from nuget.org.

## Layout

```
autokit/                     Python package: files.py, validate.py, report.py, sample.py, __main__.py
config/                      organise.rules.json, orders.rules.json
tests/                       pytest suite
dotnet/TaskRunner.Core/      Jobs/ (model, loader, planner), Execution/ (executor, process runner,
                             history), Builtins/ (hash-manifest, verify-manifest, zip, cleanup)
dotnet/TaskRunner.Cli/       taskrunner command line
dotnet/TaskRunner.Tests/     xUnit tests
jobs/                        daily-orders.json, housekeeping.json
docs/job-files.md            job file reference
```

## Results on the sample data

Sample inbox (seed 3): 5 order files of 200 rows with 32 rows deliberately
broken, plus 36 documents of which 7 are content duplicates under other names.

| Check | Result |
|---|---|
| Broken order rows caught by `validate` | 32 of 32, with no false positives (the test suite asserts this) |
| Issues by rule | max 7, min 6, pattern 6, lookup 5, required 3, uniqueness 2, type 2, allowed 1 |
| Accepted rows / revenue in the orders report | 968 rows, 6,446,227.41 |
| Duplicate documents found by `dupes` | 7 redundant files in 6 groups |
| Files sorted by `organise` | 41 (5 order files by month, invoices, delivery notes, scans, logs, unsorted) |

`taskrunner run jobs/daily-orders.json`: 8 steps in 5 stages, all OK in about
4 s on this machine; the two steps that write Excel files take 1.4-1.7 s each.
A second run finds all 41 files already sorted and reports them as duplicates
instead of overwriting them. `housekeeping` verified 41 files against the
manifest, archived the 36 older than 30 days, and re-fingerprinted the 5 left;
tampering with the sorted folder makes `verify-sorted` fail and the archive
step is skipped, as intended.

Tests: 25 pytest tests and 23 xUnit tests pass. Writing the executor tests
found a real bug: when a step failed, its direct dependents were skipped but a
step two levels down could still be started in the same scheduling pass. It is
fixed, and `Failure_skips_downstream_but_not_independent_branches` covers it.

Not measured: time saved compared with doing this by hand. There is no real
manual baseline here, so there is no number for it.

## Next steps

- A schedule (cron expression) in the job file and a Windows service / systemd host
- Email or Teams notification on failure, using the step summaries
- Resume a failed run from the failed step instead of from the start
- Rule sets for more file types (Excel input, fixed-width files)
