// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using NUnit.Framework;

namespace Nethermind.Arkiv.Native.Test;

/// <summary>
/// Where the bindings look for the library with no path configured: beside their assembly, then in the application's
/// base directory, then beside the executable, then in the directories the host lists for native libraries, in their
/// order; with none there, the operating system's loader searches.
/// </summary>
public class ArkivNativePathTests
{
    private string _root = null!;

    [SetUp]
    public void CreateRoot() => _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"arkiv-path-{Guid.NewGuid():N}")).FullName;

    [TearDown]
    public void DeleteRoot() => Directory.Delete(_root, recursive: true);

    private string Dir(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    [TestCase("bindings,application,executable,native1,native2", "bindings")]
    [TestCase("application,executable,native1,native2", "application")]
    [TestCase("executable,native1,native2", "executable")]
    [TestCase("native1,native2", "native1")]
    [TestCase("native2", "native2")]
    [TestCase("", null)]
    public void Takes_the_first_directory_holding_the_library(string holding, string? expected)
    {
        foreach (string name in holding.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            File.WriteAllBytes(Path.Combine(Dir(name), ArkivNative.LibraryFileName), []);
        }

        string? result = ArkivNative.ResolveLibraryPath(
            null,
            Path.Combine(Dir("bindings"), "Nethermind.Arkiv.Bindings.dll"),
            Dir("application"),
            Path.Combine(Dir("executable"), "app"),
            // As the host lists them: separated, each with a trailing separator, an empty entry among them.
            string.Join(Path.PathSeparator, Dir("native1") + Path.DirectorySeparatorChar, string.Empty, Dir("native2") + Path.DirectorySeparatorChar));

        Assert.That(result, Is.EqualTo(expected is null ? null : Path.Combine(_root, expected, ArkivNative.LibraryFileName)));
    }

    [Test]
    public void Searches_on_when_the_assembly_and_executable_locations_are_empty()
    {
        string applicationPath = Path.Combine(Dir("application"), ArkivNative.LibraryFileName);
        File.WriteAllBytes(applicationPath, []);

        Assert.That(ArkivNative.ResolveLibraryPath(null, string.Empty, Dir("application"), null, null), Is.EqualTo(applicationPath));
    }

    [Test]
    public void Preserves_explicit_library_override()
    {
        File.WriteAllBytes(Path.Combine(Dir("application"), ArkivNative.LibraryFileName), []);
        const string explicitPath = "/custom/libarkiv_ffi.so";

        Assert.That(ArkivNative.ResolveLibraryPath(explicitPath, string.Empty, Dir("application"), null, null), Is.EqualTo(explicitPath));
    }
}
