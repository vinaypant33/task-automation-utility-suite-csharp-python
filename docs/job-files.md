# Job files

A job is a JSON file (comments and trailing commas allowed) listing steps and
what each one depends on. `taskrunner` runs a step as soon as everything it
depends on has succeeded, up to `maxParallel` steps at a time.

```jsonc
{
  "name": "daily-orders",
  "maxParallel": 2,
  "variables": { "work": "work", "day": "${now:yyyyMMdd}" },
  "steps": [
    { "id": "make-inbox", "run": "python -m autokit sample --out ${work}" },
    { "id": "validate", "run": "python -m autokit validate ${work}/inbox/orders_*.csv --rules config/orders.rules.json --base ${work}",
      "dependsOn": ["make-inbox"], "retries": 2, "retryDelaySeconds": 5, "timeoutSeconds": 120 },
    { "id": "fingerprint", "task": "hash-manifest",
      "with": { "folder": "${work}/sorted", "out": "${work}/out/manifest-${day}.csv" }, "dependsOn": ["validate"] }
  ]
}
```

## Step fields

| Field | Meaning | Default |
|---|---|---|
| `id` | unique name, used in `dependsOn` and the history | required |
| `run` | command line of a program to start (no shell; quote arguments with spaces) | one of `run` / `task` |
| `task` + `with` | a built-in task and its arguments | |
| `dependsOn` | ids that must succeed first | none |
| `workingDirectory` | folder to run in, relative to where `taskrunner` was started | current folder |
| `retries` | extra attempts after a failure or timeout | 0 |
| `retryDelaySeconds` | wait before the first retry; doubles each time (5, 10, 20 ...) | 1 |
| `timeoutSeconds` | the process tree is killed after this | 300 |
| `continueOnError` | record the failure but let dependents run | false |

A step **succeeds** when its exit code is 0. If it fails, every step that
depends on it, directly or through other steps, is **skipped**; steps on other
branches carry on. The job's exit code is 0 only if nothing failed or was
skipped.

If the last line a step prints is a JSON object, the runner keeps it as the
step's summary and writes it to the history. Every `autokit` command does this.

## Variables

- `${name}`: a job variable; variables can use earlier ones
- `${now:FORMAT}`: run time in a .NET date format, e.g. `${now:yyyy-MM-dd}`
- `${env:NAME}`: an environment variable (an error if it is not set)

Override a variable for one run: `taskrunner run job.json --var work=D:/ops/today`.

## Built-in tasks

| Task | Arguments | Does |
|---|---|---|
| `hash-manifest` | `folder`, `out`, `pattern` (`*`) | writes `path,size,sha256` for every file |
| `verify-manifest` | `folder`, `manifest` | exit 1 if any file is missing, changed or new |
| `zip` | `folder`, `out`, `pattern` (`*`) | zips matching files, keeping sub-folders, and re-opens the zip to check the count |
| `cleanup` | `folder`, `olderThanDays` (30), `pattern` (`*`), `apply` (false) | deletes old files; lists them only unless `apply` is `true` |

## Checking a job before running it

```bash
taskrunner validate jobs/daily-orders.json   # ids, dependencies, cycles, variables
taskrunner plan jobs/daily-orders.json       # the stages, with variables filled in
taskrunner run jobs/daily-orders.json --dry-run
```

All problems in a job file are reported together, for example:

```
invalid job file:
         step id 'validate' is used twice
         step 'report' depends on unknown step 'validte'
```
