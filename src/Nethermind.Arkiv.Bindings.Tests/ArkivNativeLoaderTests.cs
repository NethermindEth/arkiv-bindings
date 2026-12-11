// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Nethermind.Arkiv.Native.Test;

/// <summary>
/// The bindings refuse, before they open a store or list one, a native library whose ABI is not the one they were
/// written for — one that predates versioning (no <c>arkiv_abi_version</c>) or reports another version — and say which
/// they found. They refuse a configured library path with no file there too, and report a configured library that cannot
/// be loaded with the loader's reason. The library is chosen once, so every call goes to one module: a later
/// <see cref="ArkivNative.Configure"/> naming another library is refused, before or after the first call, and racing it
/// with the first call ends one way or the other, never both. The library is loaded by file, so the load context the
/// bindings run in is not asked for it. Each case that configures or loads the library runs in a load context of its
/// own, so that this process's stays unconfigured.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivNativeLoaderTests
{
    /// <summary>The package's library for this platform, where a build that is not RID-specific puts it.</summary>
    private static string PackagedLibrary => Path.Combine(AppContext.BaseDirectory, "runtimes", Rid, "native", ArkivNative.LibraryFileName);

    private static string Rid =>
        $"{(OperatingSystem.IsMacOS() ? "osx" : OperatingSystem.IsWindows() ? "win" : "linux")}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";

    /// <summary>
    /// A library without the export, standing in for one built before versioning: the runtime's own
    /// <c>libSystem.Native</c> unless <c>ARKIV_LEGACY_LIBRARY</c> names another (such as a shim built from an earlier
    /// source).
    /// </summary>
    private static string LegacyLibrary => Environment.GetEnvironmentVariable("ARKIV_LEGACY_LIBRARY")
        ?? Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), OperatingSystem.IsMacOS() ? "libSystem.Native.dylib" : "libSystem.Native.so");

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint AbiVersionCall();

    [Test]
    public void The_packaged_library_reports_the_version_the_bindings_need()
    {
        Assert.That(PackagedLibrary, Does.Exist, "the library built for this platform");
        IntPtr library = NativeLibrary.Load(PackagedLibrary);
        try
        {
            AbiVersionCall version = Marshal.GetDelegateForFunctionPointer<AbiVersionCall>(NativeLibrary.GetExport(library, "arkiv_abi_version"));
            Assert.That(version(), Is.EqualTo(ArkivNative.AbiVersion));
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    [TestCase(1u, "is of ABI version 1")]
    [TestCase(2u, "is of ABI version 2")]
    [TestCase(4u, "is of ABI version 4")]
    [TestCase(0u, "is of ABI version 0")]
    [TestCase(null, "has no arkiv_abi_version export (it predates versioning)")]
    public void Refuses_a_library_of_another_version(uint? actual, string found)
    {
        BadImageFormatException e = Assert.Throws<BadImageFormatException>(() => ArkivNative.EnsureAbi(actual, "/x/libarkiv_ffi.so"))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(e.Message, Does.Contain($"'/x/libarkiv_ffi.so' {found}"));
            Assert.That(e.Message, Does.Contain($"need ABI version {ArkivNative.AbiVersion}"));
            Assert.That(e.FileName, Is.EqualTo("/x/libarkiv_ffi.so"));
        }
    }

    [Test]
    public void Accepts_the_library_of_its_version() => Assert.DoesNotThrow(() => ArkivNative.EnsureAbi(ArkivNative.AbiVersion, "/x/libarkiv_ffi.so"));

    /// <summary>
    /// A configured path with no file there is refused when the bindings are configured, before any store opens, and the
    /// path is not kept: a search would otherwise load another library of that name. A later configuration naming a file
    /// is then the one that counts.
    /// </summary>
    [Test]
    public void Refuses_a_configured_library_path_with_no_file()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"arkiv-loader-{Guid.NewGuid():N}", ArkivNative.LibraryFileName);
        AssemblyLoadContext context = NewContext();
        try
        {
            Type native = Bindings(context, typeof(ArkivNative).Assembly.Location);
            MethodInfo configure = native.GetMethod(nameof(ArkivNative.Configure))!;

            TargetInvocationException e = Assert.Throws<TargetInvocationException>(() => configure.Invoke(null, [missing]))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(e.InnerException, Is.TypeOf<FileNotFoundException>());
                Assert.That(((FileNotFoundException)e.InnerException!).FileName, Is.EqualTo(missing));
                Assert.That(LibraryPath(native), Is.Null, "the path is not kept");
            }

            configure.Invoke(null, [PackagedLibrary]);
            Assert.That(LibraryPath(native), Is.EqualTo(PackagedLibrary), "the first configuration that succeeds counts");
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// A configured library the loader cannot load fails with its path and the loader's reason before a store opens, and
    /// neither a search nor the package's library, a compatible copy, is tried in its place: a file that is no library,
    /// and one gone after the bindings were configured. The reason is there also for the first failed load in the
    /// process, from which the runtime leaves it out.
    /// </summary>
    [TestCase(false, "file too short")]
    [TestCase(true, "No such file or directory")]
    public void Fails_with_the_loader_cause_when_the_configured_library_cannot_load(bool gone, string cause)
    {
        string root = NewDirectory();
        string library = Path.Combine(root, ArkivNative.LibraryFileName);
        File.WriteAllBytes(library, []);
        AssemblyLoadContext context = NewContext();
        try
        {
            Type native = Bindings(context, typeof(ArkivNative).Assembly.Location);
            native.GetMethod(nameof(ArkivNative.Configure))!.Invoke(null, [library]);
            if (gone) File.Delete(library);
            string store = Path.Combine(root, "store");

            TargetInvocationException e = Assert.Throws<TargetInvocationException>(() => native.GetMethod(nameof(ArkivNative.Open))!.Invoke(null, [ArkivNativeTests.Genesis, store]))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(e.InnerException, Is.InstanceOf<DllNotFoundException>().Or.InstanceOf<BadImageFormatException>());
                Assert.That(e.InnerException!.Message, Does.Contain($"could not be loaded from '{library}'"));
                // The loader's words are glibc's dlerror on Linux; macOS's loader words them its own way.
                if (OperatingSystem.IsLinux()) Assert.That(e.InnerException!.Message, Does.Contain(cause));
                Assert.That(Directory.Exists(store), Is.False, "no store was opened");
            }
        }
        finally
        {
            context.Unload();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A configured path relative to the working directory, here a bare file name, names the file found there when the
    /// bindings are configured, and is kept as that file's absolute path: the library loaded later is that file, though
    /// the working directory has changed since and the loader would look for a bare name elsewhere.
    /// </summary>
    [Test]
    public void Keeps_a_relative_configured_library_path_as_the_file_it_named()
    {
        const string Name = "libarkiv-relative";
        string root = NewDirectory();
        File.CreateSymbolicLink(Path.Combine(root, Name), PackagedLibrary);
        string workingDirectory = Environment.CurrentDirectory;
        AssemblyLoadContext context = NewContext();
        try
        {
            Type native = Bindings(context, typeof(ArkivNative).Assembly.Location);
            Environment.CurrentDirectory = root;
            string named = Path.Combine(Environment.CurrentDirectory, Name);
            native.GetMethod(nameof(ArkivNative.Configure))!.Invoke(null, [Name]);
            Environment.CurrentDirectory = workingDirectory;

            Assert.That(LibraryPath(native), Is.EqualTo(named));
            byte[] opened = (byte[])native.GetMethod(nameof(ArkivNative.Open))!.Invoke(null, [ArkivNativeTests.Genesis, null])!;
            native.GetMethod(nameof(ArkivNative.Close))!.Invoke(null, [BitConverter.ToUInt64(opened)]);
        }
        finally
        {
            Environment.CurrentDirectory = workingDirectory;
            context.Unload();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A library without the export, loaded as the bindings load one: their assembly in a load context of its own (the
    /// library binds once per assembly instance), pointed at the library, then asked to open a chain.
    /// </summary>
    [Test]
    public void Refuses_a_library_without_the_version_export_before_opening_a_store()
    {
        string library = LegacyLibrary;
        if (!File.Exists(library)) Assert.Ignore($"no library at {library}");
        AssertRefusedBeforeOpening(library, $"'{Path.GetFullPath(library)}' has no arkiv_abi_version export");
    }

    /// <summary>
    /// A library of the previous ABI, whose builds cannot report the accounts their block wrote, is refused with the
    /// version it reports before a store opens. <c>ARKIV_PREVIOUS_LIBRARY</c> names one, such as a shim built from the
    /// source before the version went up; without it there is none to load and the test is skipped.
    /// </summary>
    [Test]
    public void Refuses_a_library_of_the_previous_version_before_opening_a_store()
    {
        string? library = Environment.GetEnvironmentVariable("ARKIV_PREVIOUS_LIBRARY");
        if (library is null || !File.Exists(library)) Assert.Ignore("ARKIV_PREVIOUS_LIBRARY names no library of the previous ABI");
        AssertRefusedBeforeOpening(library,
            $"'{Path.GetFullPath(library)}' is of ABI version {ArkivNative.AbiVersion - 1}, but these bindings need ABI version {ArkivNative.AbiVersion}");
    }

    /// <summary>
    /// The same check when no path is configured and there is no library beside the bindings' assembly, so the loader
    /// takes the one in the application's base directory: a library there without the export is refused before a store
    /// opens too.
    /// </summary>
    [Test]
    public void Refuses_a_library_beside_the_application_without_the_version_export()
    {
        string library = LegacyLibrary;
        if (!File.Exists(library)) Assert.Ignore($"no library at {library}");

        // Read while the base directory is still the test's own: the genesis path is relative to it.
        string genesis = ArkivNativeTests.Genesis;
        const string BaseDirectoryKey = "APP_CONTEXT_BASE_DIRECTORY";
        object? baseDirectory = AppContext.GetData(BaseDirectoryKey);
        string root = NewDirectory();
        string assemblyDirectory = Directory.CreateDirectory(Path.Combine(root, "bindings")).FullName;
        string applicationDirectory = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        string assembly = Path.Combine(assemblyDirectory, Path.GetFileName(typeof(ArkivNative).Assembly.Location));
        File.Copy(typeof(ArkivNative).Assembly.Location, assembly);
        string fallback = Path.Combine(applicationDirectory, ArkivNative.LibraryFileName);
        File.CreateSymbolicLink(fallback, library);
        AssemblyLoadContext context = NewContext();
        try
        {
            AppContext.SetData(BaseDirectoryKey, applicationDirectory + Path.DirectorySeparatorChar);
            Type native = Bindings(context, assembly);
            native.GetMethod(nameof(ArkivNative.Configure))!.Invoke(null, [null]);
            string store = Path.Combine(root, "store");

            TargetInvocationException e = Assert.Throws<TargetInvocationException>(() => native.GetMethod(nameof(ArkivNative.Open))!.Invoke(null, [genesis, store]))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(LibraryPath(native), Is.EqualTo(fallback));
                Assert.That(e.InnerException, Is.TypeOf<BadImageFormatException>());
                Assert.That(e.InnerException!.Message, Does.Contain($"'{fallback}' has no arkiv_abi_version export"));
                Assert.That(Directory.Exists(store), Is.False, "no store was opened");
            }
        }
        finally
        {
            AppContext.SetData(BaseDirectoryKey, baseDirectory);
            context.Unload();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The library a <see cref="ArkivNative.Configure"/> chose is the one every call uses. Repeating that choice changes
    /// nothing; another, a library file or the search, is refused and leaves the choice as it was.
    /// </summary>
    [Test]
    public void A_configured_library_stays_the_one_every_call_uses()
    {
        string other = LegacyLibrary;
        if (!File.Exists(other)) Assert.Ignore($"no library at {other}");
        AssemblyLoadContext context = NewContext();
        try
        {
            Type native = Bindings(context, typeof(ArkivNative).Assembly.Location);
            Call(native, nameof(ArkivNative.Configure), PackagedLibrary);
            ulong handle = BitConverter.ToUInt64((byte[])Call(native, nameof(ArkivNative.Open), ArkivNativeTests.Genesis, null)!);

            Call(native, nameof(ArkivNative.Configure), PackagedLibrary);
            InvalidOperationException another = Assert.Throws<InvalidOperationException>(() => Call(native, nameof(ArkivNative.Configure), other))!;
            Assert.Throws<InvalidOperationException>(() => Call(native, nameof(ArkivNative.Configure), [null]));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(another.Message, Does.Contain($"already chosen ('{PackagedLibrary}')"));
                Assert.That(LibraryPath(native), Is.EqualTo(PackagedLibrary));
                Assert.That(((byte[])Call(native, nameof(ArkivNative.Head), handle)!).Length, Is.EqualTo(8 + 3 * 32), "the chain is still served");
            }
            Call(native, nameof(ArkivNative.Close), handle);
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// A late configuration after a library of this version was loaded: the first call, with nothing configured, loads
    /// the library (here the package's own) and every call keeps going to it. A late
    /// <see cref="ArkivNative.Configure"/> naming an older library is refused, and a call made for the first time after
    /// it, which a library of ABI 2 or earlier would not have, still reaches the library first loaded.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void A_late_configuration_cannot_move_calls_off_the_loaded_library(bool previous)
    {
        string older = OlderLibrary(previous);
        AssemblyLoadContext context = NewContext();
        try
        {
            Type native = Bindings(context, typeof(ArkivNative).Assembly.Location);
            ulong handle = BitConverter.ToUInt64((byte[])Call(native, nameof(ArkivNative.Open), ArkivNativeTests.Genesis, null)!);

            Assert.Throws<InvalidOperationException>(() => Call(native, nameof(ArkivNative.Configure), older));
            // The bindings' copy in this load context has its own exception type: compare it by name.
            Exception unknown = Assert.Catch(() => Call(native, nameof(ArkivNative.BuildReportAccounts), 0UL))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(unknown.GetType().FullName, Is.EqualTo(typeof(ArkivNativeException).FullName));
                Assert.That(unknown.GetType().GetProperty(nameof(ArkivNativeException.Status))!.GetValue(unknown)!.ToString(), Is.EqualTo(nameof(ArkivStatus.BadInput)),
                    "the call reached the loaded library, which knows no build 0");
                Assert.That(((byte[])Call(native, nameof(ArkivNative.Head), handle)!).Length, Is.EqualTo(8 + 3 * 32));
            }
            Call(native, nameof(ArkivNative.Close), handle);
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// A late configuration after an older library was refused: the first call, with nothing configured, finds an older
    /// library beside the bindings (the first place <c>Configure(null)</c> looks) and refuses it. A late
    /// <see cref="ArkivNative.Configure"/> naming the right library is refused too, and every call keeps refusing the
    /// library first loaded, by its own name.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void A_late_configuration_cannot_replace_a_refused_library(bool previous)
    {
        string older = OlderLibrary(previous);
        string root = NewDirectory();
        string assembly = BindingsBeside(root, older, out string flat);
        AssemblyLoadContext context = NewContext();
        try
        {
            Type native = Bindings(context, assembly);
            BadImageFormatException first = Assert.Throws<BadImageFormatException>(() => Call(native, nameof(ArkivNative.Open), ArkivNativeTests.Genesis, null))!;
            InvalidOperationException late = Assert.Throws<InvalidOperationException>(() => Call(native, nameof(ArkivNative.Configure), PackagedLibrary))!;
            BadImageFormatException again = Assert.Throws<BadImageFormatException>(() => Call(native, nameof(ArkivNative.Open), ArkivNativeTests.Genesis, null))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(LibraryPath(native), Is.EqualTo(flat), "with nothing configured the first call looked beside the bindings first");
                Assert.That(first.FileName, Is.EqualTo(flat));
                Assert.That(late.Message, Does.Contain($"already chosen ('{flat}')"));
                Assert.That(again.FileName, Is.EqualTo(flat), "still the library first loaded");
                Assert.That(again.Message, Does.Contain($"but these bindings need ABI version {ArkivNative.AbiVersion}"));
            }
        }
        finally
        {
            context.Unload();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A <see cref="ArkivNative.Configure"/> racing the first call either comes first, and the call uses the library it
    /// chose, or comes after the first call chose and loaded another, and is refused: never a configuration that succeeds
    /// while the call went elsewhere. The first call alone would find a library without the version export beside the
    /// bindings; the configuration names the right one.
    /// </summary>
    [Test]
    public void A_configuration_racing_the_first_call_is_either_used_or_refused()
    {
        string legacy = LegacyLibrary;
        if (!File.Exists(legacy)) Assert.Ignore($"no library at {legacy}");
        string root = NewDirectory();
        string assembly = BindingsBeside(root, legacy, out _);
        int configuredFirst = 0, calledFirst = 0;
        try
        {
            for (int i = 0; i < 24; i++)
            {
                AssemblyLoadContext context = NewContext();
                try
                {
                    Type native = Bindings(context, assembly);
                    using Barrier start = new(2);
                    Task<Exception?> configure = Task.Run(() => Outcome(start, () => Call(native, nameof(ArkivNative.Configure), PackagedLibrary)));
                    Task<Exception?> open = Task.Run(() => Outcome(start, () =>
                        Call(native, nameof(ArkivNative.Close), BitConverter.ToUInt64((byte[])Call(native, nameof(ArkivNative.Open), ArkivNativeTests.Genesis, null)!))));
                    Task.WaitAll(configure, open);

                    if (configure.Result is null)
                    {
                        Assert.That(open.Result, Is.Null, "the configuration came first, so the call used its library");
                        configuredFirst++;
                    }
                    else
                    {
                        Assert.That(configure.Result, Is.TypeOf<InvalidOperationException>());
                        Assert.That(open.Result, Is.TypeOf<BadImageFormatException>(), "the call came first and refused the library it found");
                        calledFirst++;
                    }
                }
                finally
                {
                    context.Unload();
                }
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
        TestContext.Out.WriteLine($"configuration first {configuredFirst}, call first {calledFirst}");

        static Exception? Outcome(Barrier start, Action action)
        {
            start.SignalAndWait();
            try
            {
                action();
                return null;
            }
            catch (Exception e)
            {
                return e;
            }
        }
    }

    /// <summary>
    /// Listing a store's accounts loads and checks the library as opening a chain does: an older library is refused
    /// before it can touch the directory, which stays empty (no <c>mdbx.dat</c>, no <c>mdbx.lck</c>).
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void Refuses_an_older_library_before_listing_a_store(bool previous)
    {
        string older = OlderLibrary(previous);
        string root = NewDirectory();
        string store = Directory.CreateDirectory(Path.Combine(root, "store")).FullName;
        AssemblyLoadContext context = NewContext();
        try
        {
            Type native = Bindings(context, typeof(ArkivNative).Assembly.Location);
            Call(native, nameof(ArkivNative.Configure), older);

            Exception? refused = null;
            try
            {
                Call(native, nameof(ArkivNative.StoreAccounts), store);
            }
            catch (Exception e)
            {
                refused = e;
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(refused, Is.TypeOf<BadImageFormatException>());
                Assert.That((refused as BadImageFormatException)?.FileName, Is.EqualTo(Path.GetFullPath(older)));
                Assert.That(refused?.Message ?? string.Empty, Does.Contain($"but these bindings need ABI version {ArkivNative.AbiVersion}"));
                Assert.That(Directory.EnumerateFileSystemEntries(store).Select(Path.GetFileName), Is.Empty, "the store was not touched");
            }
        }
        finally
        {
            context.Unload();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The bindings load the library themselves: a <c>DllImport</c> resolver a host set for their assembly neither stops
    /// <see cref="ArkivNative.Configure"/> nor is asked for the library.
    /// </summary>
    [Test]
    public void A_host_resolver_for_the_bindings_assembly_is_not_in_the_way()
    {
        AssemblyLoadContext context = NewContext();
        try
        {
            Type native = Bindings(context, typeof(ArkivNative).Assembly.Location);
            int asked = 0;
            NativeLibrary.SetDllImportResolver(native.Assembly, (_, _, _) =>
            {
                Interlocked.Increment(ref asked);
                return IntPtr.Zero;
            });

            Call(native, nameof(ArkivNative.Configure), PackagedLibrary);
            ulong handle = BitConverter.ToUInt64((byte[])Call(native, nameof(ArkivNative.Open), ArkivNativeTests.Genesis, null)!);
            Call(native, nameof(ArkivNative.Close), handle);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(LibraryPath(native), Is.EqualTo(PackagedLibrary));
                Assert.That(asked, Is.Zero, "the host's resolver was not asked");
            }
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// The bindings load the library with the operating system's loader, by file, so the load context they run in is not
    /// asked for it: neither its <c>LoadUnmanagedDll</c> nor a <c>ResolvingUnmanagedDll</c> handler, while the first
    /// call, with nothing configured and no library where <c>Configure(null)</c> looks, has the operating system's loader
    /// search (it finds none here) and then loads the package's library beside the bindings. No code of the host's runs
    /// while the bindings choose and load the library.
    /// </summary>
    [Test]
    public void The_load_context_is_not_asked_for_the_library()
    {
        string root = NewDirectory();
        string directory = Directory.CreateDirectory(Path.Combine(root, "bindings")).FullName;
        string assembly = Path.Combine(directory, Path.GetFileName(typeof(ArkivNative).Assembly.Location));
        File.Copy(typeof(ArkivNative).Assembly.Location, assembly);
        string packaged = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "runtimes", Rid, "native")).FullName, ArkivNative.LibraryFileName);
        File.CreateSymbolicLink(packaged, PackagedLibrary);
        AskingContext context = new();
        int handlers = 0;
        context.ResolvingUnmanagedDll += (_, _) =>
        {
            Interlocked.Increment(ref handlers);
            return IntPtr.Zero;
        };
        try
        {
            Type native = Bindings(context, assembly);
            ulong handle = BitConverter.ToUInt64((byte[])Call(native, nameof(ArkivNative.Open), ArkivNativeTests.Genesis, null)!);
            Call(native, nameof(ArkivNative.Close), handle);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(native.GetField("_loaded", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null), Is.EqualTo(packaged),
                    "the package's library beside the bindings");
                Assert.That(context.Asked, Is.Zero, "LoadUnmanagedDll was not asked");
                Assert.That(handlers, Is.Zero, "no ResolvingUnmanagedDll handler was asked");
            }
        }
        finally
        {
            context.Unload();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A collectible load context that counts the native libraries it is asked for, and loads none.</summary>
    private sealed class AskingContext() : AssemblyLoadContext($"arkiv-loader-{Guid.NewGuid():N}", isCollectible: true)
    {
        private int _asked;

        public int Asked => Volatile.Read(ref _asked);

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            Interlocked.Increment(ref _asked);
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// An older library: of the previous ABI (<c>ARKIV_PREVIOUS_LIBRARY</c>, skipped without it) or without the version
    /// export (<see cref="LegacyLibrary"/>).
    /// </summary>
    private static string OlderLibrary(bool previous)
    {
        string? library = previous ? Environment.GetEnvironmentVariable("ARKIV_PREVIOUS_LIBRARY") : LegacyLibrary;
        if (library is null || !File.Exists(library)) Assert.Ignore(previous ? "ARKIV_PREVIOUS_LIBRARY names no library of the previous ABI" : $"no library at {library}");
        return library;
    }

    /// <summary>
    /// A copy of the bindings' assembly in a directory of its own under <paramref name="root"/>, with <paramref name="library"/>
    /// beside it under the library's file name (<paramref name="flat"/>), where the first call with nothing configured looks first.
    /// </summary>
    private static string BindingsBeside(string root, string library, out string flat)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "bindings")).FullName;
        string assembly = Path.Combine(directory, Path.GetFileName(typeof(ArkivNative).Assembly.Location));
        File.Copy(typeof(ArkivNative).Assembly.Location, assembly);
        flat = Path.Combine(directory, ArkivNative.LibraryFileName);
        File.CreateSymbolicLink(flat, Path.GetFullPath(library));
        return assembly;
    }

    /// <summary>Calls the static method <paramref name="name"/> of the bindings' instance <paramref name="native"/>, throwing what it throws.</summary>
    internal static object? Call(Type native, string name, params object?[] arguments)
    {
        try
        {
            return native.GetMethod(name)!.Invoke(null, arguments);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    /// <summary>Configures the bindings, in a load context of their own, with <paramref name="library"/>, and expects the first open to refuse it.</summary>
    private static void AssertRefusedBeforeOpening(string library, string found)
    {
        string root = NewDirectory();
        AssemblyLoadContext context = NewContext();
        try
        {
            Type native = Bindings(context, typeof(ArkivNative).Assembly.Location);
            native.GetMethod(nameof(ArkivNative.Configure))!.Invoke(null, [library]);
            string store = Path.Combine(root, "store");

            TargetInvocationException e = Assert.Throws<TargetInvocationException>(() => native.GetMethod(nameof(ArkivNative.Open))!.Invoke(null, [ArkivNativeTests.Genesis, store]))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(e.InnerException, Is.TypeOf<BadImageFormatException>());
                Assert.That(e.InnerException!.Message, Does.Contain(found));
                Assert.That(((BadImageFormatException)e.InnerException).FileName, Is.EqualTo(Path.GetFullPath(library)));
                Assert.That(Directory.Exists(store), Is.False, "no store was opened");
            }
        }
        finally
        {
            context.Unload();
            Directory.Delete(root, recursive: true);
        }
    }

    internal static AssemblyLoadContext NewContext() => new($"arkiv-loader-{Guid.NewGuid():N}", isCollectible: true);

    /// <summary>The bindings' assembly loaded from <paramref name="location"/> into <paramref name="context"/>: its native interop type.</summary>
    internal static Type Bindings(AssemblyLoadContext context, string location) =>
        context.LoadFromAssemblyPath(location).GetType(typeof(ArkivNative).FullName!, throwOnError: true)!;

    /// <summary>The library the bindings' instance <paramref name="native"/> is configured to load.</summary>
    private static object? LibraryPath(Type native) => native.GetField("_libraryPath", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);

    internal static string NewDirectory() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"arkiv-loader-{Guid.NewGuid():N}")).FullName;
}
