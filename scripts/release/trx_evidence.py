"""Read flat VSTest TRX runs before applying suite-specific evidence policies."""

from collections import Counter


NS = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"


def case_identity(case):
    identity = tuple(case.get(key) for key in ("class", "method", "case"))
    if any(not isinstance(value, str) or not value.strip() for value in identity):
        raise ValueError("Case identity requires nonempty class, method and parameterized case name")
    return identity


def only(parent, name):
    children = parent.findall(NS + name)
    if len(children) != 1:
        raise ValueError(f"Expected exactly one TRX {name}")
    return children[0]


def read_observed(root):
    if root.tag != NS + "TestRun":
        raise ValueError("Expected a VSTest TestRun")
    results = only(root, "Results")
    rows = results.findall(NS + "UnitTestResult")
    if (not rows or len(results) != len(rows) or root.findall(".//{*}UnitTestResult") != rows
            or results.find(".//{*}InnerResults") is not None):
        raise ValueError("Expected nonempty, flat TRX results; nested results are unsupported")

    definitions = {}
    declared = {}
    for definition in only(root, "TestDefinitions").findall(NS + "UnitTest"):
        test_id = definition.get("id", "")
        if not test_id.strip() or test_id in definitions:
            raise ValueError("Missing or ambiguous test definition")
        definitions[test_id] = only(definition, "TestMethod")
        if definition.find(NS + "Execution") is not None:
            declared[test_id] = only(definition, "Execution").get("id")

    observed = {"Passed": Counter(), "NotExecuted": Counter()}
    executions = {}
    for row in rows:
        test_id = row.get("testId")
        method = definitions.get(test_id)
        execution = row.get("executionId", "")
        if method is None or not execution.strip() or execution in executions:
            raise ValueError("Missing test definition or missing/duplicate execution identity")
        executions[execution] = test_id
        identity = case_identity({"class": method.get("className"), "method": method.get("name"),
                                  "case": row.get("testName")})
        outcome = row.get("outcome")
        if outcome not in observed:
            raise ValueError(f"Unsuccessful or unknown test outcome: {identity!r} ({outcome})")
        observed[outcome][identity] += 1

    # Parameterized tests can share a definition. Its declared execution, when
    # present, must still belong to that definition, not to an unrelated test.
    if any(executions.get(execution) != test_id for test_id, execution in declared.items()):
        raise ValueError("TRX execution does not match its test definition")

    summary = only(root, "ResultSummary")
    passed = sum(observed["Passed"].values())
    if not passed or summary.get("outcome") != "Completed":
        raise ValueError("Missing or unsuccessful TRX summary")
    counters = only(summary, "Counters")
    expected = {"total": len(rows), "passed": passed, "executed": passed, "failed": 0}
    for key, value in expected.items():
        if int(counters.get(key, "-1")) != value:
            raise ValueError(f"TRX counter mismatch: {key}")
    # VSTest can leave notExecuted at zero even when xUnit reports skipped rows.
    if int(counters.get("notExecuted", "0")) not in (0, len(rows) - passed):
        raise ValueError("TRX counter mismatch: notExecuted")
    for key in ("error", "timeout", "aborted", "inconclusive", "passedButRunAborted",
                "notRunnable", "disconnected", "warning", "completed", "inProgress", "pending"):
        if int(counters.get(key, "0")) != 0:
            raise ValueError(f"TRX counter mismatch: {key}")
    return observed
