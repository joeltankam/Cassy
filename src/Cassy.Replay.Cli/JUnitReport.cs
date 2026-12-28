using System.Globalization;
using System.Xml;

namespace Cassy.Replay.Cli;

/// <summary>Collect only recording IDs and comparison metadata, never request content or diagnostic text.</summary>
internal sealed class JUnitReport : IDisposable
{
    private readonly string _destination;
    private readonly FileStream _stream;
    private readonly List<Entry> _entries = [];
    private bool _published;

    private readonly record struct Entry(Guid Id, ReplayFailureKind? Failure, int? Expected, int? Actual);

    public JUnitReport(string path)
    {
        try
        {
            _destination = Path.GetFullPath(path);
            if (File.Exists(_destination) || Directory.Exists(_destination))
                throw new UsageException("Choose a new --junit file. Existing reports are never overwritten.");

            var temporary = Path.Combine(Path.GetDirectoryName(_destination)!, Path.GetRandomFileName());
            _stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new UsageException("Cannot create the JUnit report. Choose a new file in a writable directory.");
        }
    }

    public void Add(ReplayOutcome outcome)
    {
        lock (_entries)
        {
            _entries.Add(new Entry(outcome.Request.Id, outcome.FailureKind, outcome.ExpectedStatusCode, outcome.StatusCode));
        }
    }

    public void Publish(ReplayResult result, bool preview, bool emptyFailure, CancellationToken token)
    {
        try
        {
            var name = preview ? "Cassy.Preview" : "Cassy.Replay";
            using (var writer = XmlWriter.Create(_stream, new XmlWriterSettings { Indent = true, CloseOutput = true }))
            {
                writer.WriteStartElement("testsuite");
                writer.WriteAttributeString("name", name);
                writer.WriteAttributeString("tests", emptyFailure ? "1" : result.Total.ToString(CultureInfo.InvariantCulture));
                writer.WriteAttributeString("failures", emptyFailure ? "1" : result.Failed.ToString(CultureInfo.InvariantCulture));
                writer.WriteAttributeString("errors", "0");
                writer.WriteAttributeString("skipped", "0");
                if (emptyFailure)
                {
                    writer.WriteStartElement("testcase");
                    writer.WriteAttributeString("classname", name);
                    writer.WriteAttributeString("name", "Selection");
                    WriteFailure(writer, "EmptySelection", "No recordings matched the selection.");
                    writer.WriteEndElement();
                }
                var occurrences = new Dictionary<Guid, int>();
                foreach (var entry in _entries)
                {
                    token.ThrowIfCancellationRequested();
                    var occurrence = occurrences.GetValueOrDefault(entry.Id) + 1;
                    occurrences[entry.Id] = occurrence;
                    writer.WriteStartElement("testcase");
                    writer.WriteAttributeString("classname", name);
                    writer.WriteAttributeString("name", occurrence == 1 ? entry.Id.ToString() : $"{entry.Id} ({occurrence})");
                    if (entry.Failure is { } failure)
                    {
                        var message = failure == ReplayFailureKind.StatusMismatch
                            ? $"Expected HTTP {entry.Expected}, received HTTP {entry.Actual}."
                            : failure.ToString();
                        WriteFailure(writer, failure.ToString(), message);
                    }
                    writer.WriteEndElement();
                }
                writer.WriteEndElement();
            }

            token.ThrowIfCancellationRequested();
            File.Move(_stream.Name, _destination);
            _published = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UsageException("Replay completed but the JUnit report could not be published.");
        }
    }

    private static void WriteFailure(XmlWriter writer, string type, string message)
    {
        writer.WriteStartElement("failure");
        writer.WriteAttributeString("type", type);
        writer.WriteAttributeString("message", message);
        writer.WriteString(message);
        writer.WriteEndElement();
    }

    public void Dispose()
    {
        _stream.Dispose();
        if (!_published) File.Delete(_stream.Name);
    }
}
