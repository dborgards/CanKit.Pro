using System;
using System.IO;
using AwesomeAssertions;
using CanKit.Pro.CANopen;
using EdsDcfNet.Validation;

namespace CanKit.Pro.Tests.TestCases.CANopen;

/// <summary>The files under <c>TestCases/CANopen/Fixtures</c>, read as text. Path.Combine is
/// avoided on purpose: CodeQL flags it ("may silently drop its earlier arguments") even when every
/// later segment is a literal. Only known fixture names are accepted, and the path is joined with
/// the directory separator, which cannot drop the base directory.</summary>
internal static class CanOpenFixtures
{
    /// <summary>Apply generic file, reader and model checks to a positive EDS before binding it.</summary>
    internal static CanOpenDeviceDescription ValidatedEds(string name)
    {
        var text = Text(name);
        var checks = new CanOpenIniValidationOptions { IncludeReaderDiagnostics = true, IncludeModelValidation = true };
        CanOpenIniValidator.ValidateString(text, CanOpenIniFormat.Eds, name, checks).Should().BeEmpty();
        return CanOpenDeviceDescription.ParseEds(text);
    }

    public static string Text(string name)
    {
        if (name is not ("device.eds" or "quirky.eds" or "device.dcf" or "safety.dcf" or "cia401.eds" or "cia401-digital.eds"
            or "cia402-drive.eds" or "cia404-sensor.eds" or "cia406-encoder.eds" or "cia408-pq-valve.eds"))
            throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown fixture.");
        var sep = Path.DirectorySeparatorChar;
        var dir = AppContext.BaseDirectory.TrimEnd(sep, Path.AltDirectorySeparatorChar);
        return File.ReadAllText(dir + sep + "TestCases" + sep + "CANopen" + sep + "Fixtures" + sep + name);
    }
}
