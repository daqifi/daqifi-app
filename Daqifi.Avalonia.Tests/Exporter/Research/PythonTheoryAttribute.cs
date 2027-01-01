using Xunit;

namespace Daqifi.Avalonia.Tests.Exporter.Research;

/// <summary>A test that needs the Python program of <c>DAQIFI_PYTHON</c>, with the libraries of <c>check_export.py</c>.</summary>
public sealed class PythonTheoryAttribute : TheoryAttribute
{
    public static string? Python => Environment.GetEnvironmentVariable("DAQIFI_PYTHON");

    public PythonTheoryAttribute()
    {
        if (string.IsNullOrEmpty(Python)) { Skip = "DAQIFI_PYTHON names no Python. See check_export.py."; }
    }
}
