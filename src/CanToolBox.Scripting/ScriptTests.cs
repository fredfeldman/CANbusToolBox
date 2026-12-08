using System.Globalization;
using System.Net;
using System.Text;
using System.Xml;

namespace CanToolBox.Scripting;

public enum TestOutcome
{
    Passed,

    /// <summary>A check failed, or something the test waited for did not come.</summary>
    Failed,

    /// <summary>The test threw something other than a failed check: a bug in the test, or a broken connection.</summary>
    Error,
}

/// <summary>One test of a script: <c>await Test("name", async () => { … })</c>.</summary>
public sealed record TestResult(string Name, TestOutcome Outcome, TimeSpan Duration, string? Message)
{
    public bool Passed => Outcome == TestOutcome.Passed;
}

/// <summary>A check in a test did not hold. Thrown by <c>Check</c>, <c>CheckRange</c> and the <c>WaitFor…</c> methods.</summary>
public sealed class TestFailedException : Exception
{
    public TestFailedException()
    {
    }

    public TestFailedException(string message)
        : base(message)
    {
    }

    public TestFailedException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>The tests of one run, as JUnit XML (for CI servers) or as a stand-alone HTML page.</summary>
public sealed class TestReport
{
    public TestReport(string suite, IReadOnlyList<TestResult> results, DateTimeOffset started, TimeSpan duration)
    {
        ArgumentNullException.ThrowIfNull(suite);
        ArgumentNullException.ThrowIfNull(results);
        Suite = suite;
        Results = results;
        Started = started;
        Duration = duration;
    }

    /// <summary>The name of the test file, without its folder.</summary>
    public string Suite { get; }

    public IReadOnlyList<TestResult> Results { get; }

    public DateTimeOffset Started { get; }

    public TimeSpan Duration { get; }

    /// <summary>A note shown under the title, such as the device tested on.</summary>
    public string? Note { get; init; }

    /// <summary>Why the script itself failed (did not compile, threw outside a test), or null.</summary>
    public string? ScriptError { get; init; }

    public int Passed => Results.Count(r => r.Outcome == TestOutcome.Passed);

    public int Failed => Results.Count(r => r.Outcome == TestOutcome.Failed);

    public int Errors => Results.Count(r => r.Outcome == TestOutcome.Error) + (ScriptError is null ? 0 : 1);

    /// <summary>Every test passed and the script itself ran to its end. A script without tests does not count as passed.</summary>
    public bool AllPassed => Results.Count > 0 && Passed == Results.Count && ScriptError is null;

    /// <summary>"3 passed, 1 failed, 0 errors (2.1 s)".</summary>
    public string Summary() => string.Create(CultureInfo.InvariantCulture,
        $"{Passed} passed, {Failed} failed, {Errors} error{(Errors == 1 ? string.Empty : "s")} ({Duration.TotalSeconds:0.0} s)");

    /// <summary>JUnit XML as Jenkins, GitLab, Azure DevOps and GitHub test reporters read it.</summary>
    public void WriteJUnit(TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(output);
        using var xml = XmlWriter.Create(output, new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) });
        xml.WriteStartDocument();
        xml.WriteStartElement("testsuites");
        xml.WriteStartElement("testsuite");
        xml.WriteAttributeString("name", Suite);
        xml.WriteAttributeString("tests", Num(Results.Count + (ScriptError is null ? 0 : 1)));
        xml.WriteAttributeString("failures", Num(Failed));
        xml.WriteAttributeString("errors", Num(Errors));
        xml.WriteAttributeString("skipped", "0");
        xml.WriteAttributeString("time", Seconds(Duration));
        xml.WriteAttributeString("timestamp", Started.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
        foreach (TestResult r in Results)
        {
            xml.WriteStartElement("testcase");
            xml.WriteAttributeString("name", r.Name);
            xml.WriteAttributeString("classname", Suite);
            xml.WriteAttributeString("time", Seconds(r.Duration));
            if (r.Outcome != TestOutcome.Passed)
            {
                xml.WriteStartElement(r.Outcome == TestOutcome.Failed ? "failure" : "error");
                xml.WriteAttributeString("message", Clean(r.Message ?? string.Empty));
                xml.WriteString(Clean(r.Message ?? string.Empty));
                xml.WriteEndElement();
            }

            xml.WriteEndElement();
        }

        if (ScriptError is not null)
        {
            // A script that broke off is a test of its own, so a CI server shows it even when no test ran.
            xml.WriteStartElement("testcase");
            xml.WriteAttributeString("name", "(script)");
            xml.WriteAttributeString("classname", Suite);
            xml.WriteAttributeString("time", "0");
            xml.WriteStartElement("error");
            xml.WriteAttributeString("message", Clean(ScriptError));
            xml.WriteString(Clean(ScriptError));
            xml.WriteEndElement();
            xml.WriteEndElement();
        }

        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndDocument();
    }

    /// <summary>One HTML page with no outside files: a summary and a row per test.</summary>
    public void WriteHtml(TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(output);
        string verdict = AllPassed ? "PASSED" : "FAILED";
        output.Write($$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <title>{{H(Suite)}}: {{verdict}}</title>
            <style>
            body { font-family: Segoe UI, Arial, sans-serif; margin: 2em; color: #222; }
            h1 { font-size: 1.4em; margin-bottom: 0.2em; }
            .meta { color: #666; margin-bottom: 1.2em; }
            .verdict { display: inline-block; padding: 0.2em 0.7em; border-radius: 4px; color: #fff; font-weight: 600; }
            .PASSED, .Passed { background: #2e7d32; }
            .FAILED, .Failed { background: #c62828; }
            .Error { background: #ef6c00; }
            table { border-collapse: collapse; min-width: 40em; }
            th, td { text-align: left; padding: 0.35em 0.8em; border-bottom: 1px solid #ddd; vertical-align: top; }
            td.outcome span { color: #fff; padding: 0.1em 0.5em; border-radius: 3px; font-size: 0.9em; }
            td.time { text-align: right; white-space: nowrap; }
            td.message { font-family: Consolas, monospace; white-space: pre-wrap; }
            </style>
            </head>
            <body>
            <h1>{{H(Suite)}} <span class="verdict {{verdict}}">{{verdict}}</span></h1>
            <div class="meta">{{H(Started.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture))}} · {{H(Summary())}}{{(Note is null ? string.Empty : " · " + H(Note))}}</div>

            """);
        if (ScriptError is not null) output.Write($"<p><span class=\"verdict Error\">Script error</span> {H(ScriptError)}</p>\n");
        output.Write("<table>\n<tr><th>Test</th><th>Result</th><th>Time</th><th>Message</th></tr>\n");
        foreach (TestResult r in Results)
        {
            output.Write(string.Create(CultureInfo.InvariantCulture,
                $"<tr><td>{H(r.Name)}</td><td class=\"outcome\"><span class=\"{r.Outcome}\">{r.Outcome}</span></td><td class=\"time\">{r.Duration.TotalMilliseconds:0} ms</td><td class=\"message\">{H(r.Message ?? string.Empty)}</td></tr>\n"));
        }

        output.Write("</table>\n</body>\n</html>\n");
    }

    public void SaveJUnit(string path) => Save(path, WriteJUnit);

    public void SaveHtml(string path) => Save(path, WriteHtml);

    private static void Save(string path, Action<TextWriter> write)
    {
        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        write(writer);
    }

    private static string H(string text) => WebUtility.HtmlEncode(text);

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);

    private static string Seconds(TimeSpan t) => t.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>XML 1.0 has no place for most control characters; a message quoting raw bytes could hold some.</summary>
    private static string Clean(string text) => new([.. text.Where(c => c is '\t' or '\n' or '\r' or (>= ' ' and not '￾' and not '￿'))]);
}
