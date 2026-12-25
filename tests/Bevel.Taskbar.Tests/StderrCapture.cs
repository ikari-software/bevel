using System;
using System.IO;
using System.Text;
using System.Threading;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// Captures <see cref="Console.Error"/> for the duration of a block, thread-safely.
///
/// <para>Exists because <c>TaskbarLog.Info</c>/<c>InfoOffThread</c> — the taskbar's always-on
/// diagnostic sink — writes there, and stacks-switchover Task 6b made two states' DETECTABILITY part
/// of the contract: a dropped stale surface assignment, and an assignment withheld because the region
/// directory could not be secured. Asserting "it was reported" needs the report to be readable.</para>
///
/// <para>Hand-rolled rather than <see cref="StringWriter"/> or
/// <see cref="TextWriter.Synchronized"/>, and both for measured reasons: <c>StringWriter</c> is not
/// thread-safe and <c>InfoOffThread</c> writes from a thread-pool thread, while
/// <c>TextWriter.Synchronized(new StringWriter())</c>'s <c>ToString()</c> returns its TYPE NAME, not
/// the captured text — so the obvious spelling silently never matches.</para>
///
/// <para><see cref="Console.SetError"/> is process-global, so <see cref="WaitFor"/> must be used to
/// settle an off-thread write BEFORE disposal restores the real stream; a late write would otherwise
/// land in the test host's own stderr and this would read an empty buffer. Assertions should match a
/// distinctive substring, since unrelated always-on lines from the same process can interleave.</para>
/// </summary>
internal sealed class StderrCapture : TextWriter
{
    private readonly StringBuilder _text = new();
    private readonly TextWriter _previous;

    public StderrCapture()
    {
        _previous = Console.Error;
        Console.SetError(this);
    }

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value)
    {
        lock (_text) _text.Append(value);
    }

    public override void Write(string? value)
    {
        lock (_text) _text.Append(value);
    }

    public override void WriteLine(string? value)
    {
        lock (_text) _text.Append(value).Append('\n');
    }

    public string Text
    {
        get { lock (_text) return _text.ToString(); }
    }

    public bool Contains(string needle) => Text.Contains(needle, StringComparison.Ordinal);

    /// <summary>Polls for up to two seconds for <paramref name="needle"/> to appear, so a report
    /// emitted off-thread is settled before the caller asserts (or restores stderr).</summary>
    public bool WaitFor(string needle)
    {
        for (var i = 0; i < 400 && !Contains(needle); i++) Thread.Sleep(5);
        return Contains(needle);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Console.SetError(_previous);
        base.Dispose(disposing);
    }
}
