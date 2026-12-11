// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Nethermind.Arkiv.Native;

/// <summary>What a call into the native library came to; mirrors <c>arkiv_ffi::Status</c>.</summary>
public enum ArkivStatus
{
    Ok = 0,
    StateRootMismatch = 1,
    InvalidBlock = 2,
    NotOnHead = 3,
    BadInput = 4,
    Internal = 5,
}

/// <summary>What <see cref="ArkivNative.ExecuteBlock"/> does with a block that executes to its header's root; mirrors <c>arkiv_ffi::Apply</c>.</summary>
public enum ArkivApply
{
    /// <summary>Nothing: the store does not change.</summary>
    DryRun = 0,
    /// <summary>Commit it: the block becomes the store's head.</summary>
    Commit = 1,
    /// <summary>
    /// Hold it, sealed and uncommitted, until <see cref="ArkivNative.Adopt"/> commits it. A sibling then executes over
    /// the same head, and whichever block is adopted commits while the other leaves no trace: GolemDB has no rewind, so
    /// a committed block could only be replaced by restoring the store from a copy.
    /// </summary>
    Hold = 2,
}

/// <summary>A native call that did not succeed, with the native side's message.</summary>
public sealed class ArkivNativeException(ArkivStatus status, string message) : Exception($"{status}: {message}")
{
    public ArkivStatus Status { get; } = status;
    public string NativeMessage { get; } = message;
}

/// <summary>
/// The C ABI of <c>libarkiv_ffi</c> (<c>native/arkiv-ffi</c>): Arkiv's own executor and GolemDB store, built from the
/// Arkiv release this package's version names. A call that returns a status copies the library's output buffer out and
/// gives it back to the library before it returns, so nothing native outlives it; a status other than
/// <see cref="ArkivStatus.Ok"/> throws <see cref="ArkivNativeException"/>. Loading and checking the library fail with
/// the exceptions <see cref="Open"/> lists, which any call into the library can meet, the first one and every one after
/// a library was refused; choosing it fails with those <see cref="Configure"/> lists; and a member that checks its
/// arguments lists what it throws for them.
/// </summary>
/// <remarks>
/// Integers in the byte layouts below are little-endian unless stated otherwise.
/// <para>
/// Every call goes to one library module, chosen once (see <see cref="Configure"/>). The first call into the library
/// loads it, checks that its <c>arkiv_abi_version</c> is <see cref="AbiVersion"/>, and takes every function, the one
/// that frees returned buffers included, from that module. A library of another version, or one without the export, is
/// refused before any of its other functions runs, so before <see cref="Open"/> or <see cref="StoreAccounts"/> touches a
/// store; the error names the library and the version these bindings need, and every later call fails the same way.
/// </para>
/// <para>
/// A handle is a number the library checks, not a pointer: a call on an unknown or closed handle fails with
/// <see cref="ArkivStatus.BadInput"/>, while <see cref="Close"/> ignores a handle that is already closed. A call in
/// progress keeps its chain alive through a concurrent <see cref="Close"/>, and so does a build until it is finished or
/// aborted.
/// </para>
/// <para>
/// A commit or a hold (<see cref="ExecuteBlock"/> with <see cref="ArkivApply.Commit"/> or
/// <see cref="ArkivApply.Hold"/>) and <see cref="Adopt"/> must not run concurrently with any other call on the same
/// chain: they move the head that reads and executions run against. The calls on one build session must be ordered with
/// its <see cref="BuildFinish"/> or <see cref="BuildAbort"/>. A finish that overlaps a <see cref="BuildApply"/> or
/// <see cref="BuildReportAccounts"/> on the same session fails with <see cref="ArkivStatus.BadInput"/> if that call
/// still holds the session in the library, but can succeed if the call has already let go of it and is only returning
/// its result; either way the finish removes the session, so a failed one ends the build without a result. Later calls
/// that reach the library with that session fail with <see cref="ArkivStatus.BadInput"/>, except
/// <see cref="BuildAbort"/>, which ignores the removed session; a call whose arguments fail the bindings' own checks
/// does not reach the library. Everything else may run concurrently, dry runs and builds of the same block included.
/// </para>
/// </remarks>
public static unsafe class ArkivNative
{
    private const string Library = "arkiv_ffi";
    private const int AddressLength = 20;
    private const int HashLength = 32;

    /// <summary>
    /// The <c>arkiv_ffi::ABI_VERSION</c> these bindings are written for: the library's calls, their arguments and wire
    /// formats, and what each status means.
    /// </summary>
    public const uint AbiVersion = 3;

    /// <summary>The library's file name on this platform.</summary>
    internal static readonly string LibraryFileName =
        OperatingSystem.IsMacOS() ? $"lib{Library}.dylib" : OperatingSystem.IsWindows() ? $"{Library}.dll" : $"lib{Library}.so";

    /// <summary>Guards the choice of the library and its loading.</summary>
    private static readonly Lock Gate = new();

    /// <summary>Whether the library is chosen: by a <see cref="Configure"/> that succeeded, or by the first call that loaded one.</summary>
    private static bool _chosen;

    /// <summary>Whether the choice was left to the search: <c>Configure(null)</c>, or no <see cref="Configure"/> before the first call.</summary>
    private static bool _searched;

    /// <summary>The chosen library file; null leaves it to the operating system's loader, and then to the package's own library.</summary>
    private static string? _libraryPath;

    /// <summary>The module every call goes to, once loaded; zero before.</summary>
    private static nint _module;

    /// <summary>The loaded module as errors name it: its file, or the file name the loader's search found.</summary>
    private static string? _loaded;

    /// <summary>The loaded module's functions, published once it passed the version check.</summary>
    private static volatile Exports? _exports;

    /// <summary>Chooses the library: the file at <paramref name="path"/>, or, when null, the one <see cref="ResolveLibraryPath"/> finds.</summary>
    /// <remarks>
    /// The library is chosen once, by the first <see cref="Configure"/> that succeeds or, without one, by the first
    /// call into the library, which then chooses as <c>Configure(null)</c> does. Call it before the first call into the
    /// library.
    /// <para>
    /// A <paramref name="path"/> is checked first, whatever was chosen before: a relative one, a bare file name
    /// included, is made absolute against the working directory once, and there must be a file there, so a repeat of a
    /// file removed since fails as another missing file does. Once the library is chosen, a call that repeats the
    /// choice does nothing and any other is refused, without changing anything. Null repeats a choice left to the
    /// search (by <c>Configure(null)</c> or by a first call). A path repeats the choice when its absolute path equals,
    /// as a string, the path recorded: the absolute path configured, or the path of the file the search found where
    /// <see cref="ResolveLibraryPath"/> looks, as the search formed it, relative if it was found in a relative
    /// directory the host listed, and then no path repeats it. Another path to the same file, such as a link, does not
    /// repeat the choice. A file the operating system's loader found, or the package's own library loaded as the last
    /// resort, leaves no path recorded, so naming it is refused.
    /// </para>
    /// <para>
    /// The chosen file is the one kept and loaded. One that cannot be loaded fails with its path and the loader's
    /// reason: no search, which would load whatever library of that name it finds, is tried in its place. Without a
    /// chosen file (null, and no library where <see cref="ResolveLibraryPath"/> looks) the operating system's loader
    /// searches for the library's file name, and then the package's own library is loaded from
    /// <c>runtimes/&lt;rid&gt;/native</c> beside this assembly, or in the application's base directory when the
    /// assembly has no file of its own (bundled in a single-file application).
    /// </para>
    /// <para>
    /// The bindings load the library by file with the operating system's loader and take its functions from the loaded
    /// module, so no <c>DllImport</c> resolver of their assembly, no <c>LoadUnmanagedDll</c> of its load context and no
    /// <c>ResolvingUnmanagedDll</c> handler is consulted or set: a host's own resolver for the bindings' assembly
    /// neither conflicts with this nor changes which library they use. The bindings hold their lock while the library
    /// loads and its version is checked, so any initialization the operating system runs as it loads the library and
    /// the libraries it depends on, and the library's <c>arkiv_abi_version</c>, run under it: they must not call into
    /// the bindings.
    /// </para>
    /// </remarks>
    /// <exception cref="FileNotFoundException">
    /// There is no file at <paramref name="path"/>, whatever was chosen before: nothing changes.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The library is already chosen and <paramref name="path"/> does not repeat the choice: nothing changes.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty or not a valid path.</exception>
    public static void Configure(string? path)
    {
        string? file = path is null ? null : Path.GetFullPath(path);
        if (file is not null && !File.Exists(file))
        {
            throw new FileNotFoundException($"There is no Arkiv native library at '{file}'.", file);
        }
        lock (Gate)
        {
            if (_chosen)
            {
                if (file is null ? _searched : file == _libraryPath) return;
                throw new InvalidOperationException(
                    $"Arkiv's native library is already chosen ({Chosen()}): {nameof(Configure)} can choose it only once, before the first call into the library.");
            }
            _libraryPath = file ?? Search();
            _searched = file is null;
            _chosen = true;
        }
    }

    /// <summary>The library <c>Configure(null)</c> chooses: <see cref="ResolveLibraryPath"/> over this process's directories.</summary>
    private static string? Search() =>
        ResolveLibraryPath(null, typeof(ArkivNative).Assembly.Location, AppContext.BaseDirectory, Environment.ProcessPath,
            AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string);

    /// <summary>
    /// The library to load: <paramref name="path"/> when configured; otherwise the first library file (<c>libarkiv_ffi.so</c>
    /// on Linux, <c>libarkiv_ffi.dylib</c> on macOS) beside this assembly, in the application's base directory, beside
    /// the executable (a single-file application can extract its assemblies elsewhere, as its bundle says, and then the
    /// first two are the extraction directory), or in one of the directories the host lists for native libraries
    /// (<paramref name="nativeSearchDirectories"/>, the runtime's <c>NATIVE_DLL_SEARCH_DIRECTORIES</c>, in their order:
    /// among them those of the application's dependencies, such as the package's <c>runtimes/&lt;rid&gt;/native</c> in
    /// an application not built for one runtime, and where a single-file application extracts its native libraries);
    /// null when none has one, which leaves the search to the operating system's loader.
    /// </summary>
    internal static string? ResolveLibraryPath(string? path, string? assemblyLocation, string applicationBaseDirectory, string? executablePath,
        string? nativeSearchDirectories)
    {
        if (path is not null) return path;

        foreach (string? directory in (ReadOnlySpan<string?>)[DirectoryOf(assemblyLocation), applicationBaseDirectory, DirectoryOf(executablePath)])
        {
            if (Holding(directory) is { } candidate) return candidate;
        }
        if (nativeSearchDirectories is not null)
        {
            foreach (string directory in nativeSearchDirectories.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (Holding(directory) is { } candidate) return candidate;
            }
        }
        return null;

        static string? Holding(string? directory)
        {
            if (string.IsNullOrEmpty(directory)) return null;
            string candidate = Path.Combine(directory, LibraryFileName);
            return File.Exists(candidate) ? candidate : null;
        }
    }

    private static string? DirectoryOf(string? file) => string.IsNullOrEmpty(file) ? null : Path.GetDirectoryName(file);

    /// <summary>The choice made, for an error.</summary>
    private static string Chosen() => (_libraryPath ?? _loaded) is { } library ? $"'{library}'" : "left to the loader's search";

    /// <summary>The loaded library's functions: the gate every call into the library goes through.</summary>
    private static Exports Native() => _exports ?? Load();

    /// <summary>
    /// Loads the chosen library, choosing it first as <c>Configure(null)</c> does when nothing chose it yet, checks its
    /// version and takes its functions. A library that does not load is not chosen by a search, and the next call tries
    /// again; a loaded one stays the module every call goes to, so one refused stays refused.
    /// </summary>
    private static Exports Load()
    {
        lock (Gate)
        {
            if (_exports is { } exports) return exports;
            if (_module == 0)
            {
                string? file = _chosen ? _libraryPath : Search();
                nint module = LoadModule(file, out string library);
                if (!_chosen)
                {
                    _libraryPath = file;
                    _searched = true;
                    _chosen = true;
                }
                _loaded = library;
                _module = module;
            }
            uint? actual = NativeLibrary.TryGetExport(_module, "arkiv_abi_version", out nint version) ? ((delegate* unmanaged<uint>)version)() : null;
            EnsureAbi(actual, _loaded!);
            return _exports = new Exports(_module, _loaded!);
        }
    }

    /// <summary>
    /// Loads <paramref name="file"/>, or with none the library the operating system's loader finds by its file name, or
    /// else the package's own; <paramref name="library"/> names what was loaded. Every load is by file, through the
    /// operating system's loader alone, so none of the runtime's managed hooks for native libraries (an assembly's
    /// <c>DllImport</c> resolver, a load context's <c>LoadUnmanagedDll</c> or <c>ResolvingUnmanagedDll</c>) is asked;
    /// any initialization the loader runs as it loads the library and the libraries it depends on runs under the
    /// bindings' lock.
    /// </summary>
    private static nint LoadModule(string? file, out string library)
    {
        if (file is not null)
        {
            library = file;
            try
            {
                return NativeLibrary.Load(file);
            }
            catch (Exception exception) when (exception is DllNotFoundException or BadImageFormatException)
            {
                string message = $"Arkiv's native library could not be loaded from '{file}': {LoaderReason(exception, file)}";
                throw exception is BadImageFormatException ? new BadImageFormatException(message, file, exception) : new DllNotFoundException(message, exception);
            }
        }

        if (NativeLibrary.TryLoad(LibraryFileName, out nint found))
        {
            library = LibraryFileName;
            return found;
        }

        // Beside the bindings' assembly, or, when it has no file of its own (bundled in a single-file application), in
        // the application's base directory.
        string directory = DirectoryOf(typeof(ArkivNative).Assembly.Location) ?? AppContext.BaseDirectory;
        library = Path.Combine(directory, "runtimes", RuntimeIdentifier(), "native", LibraryFileName);
        try
        {
            return NativeLibrary.Load(library);
        }
        catch (Exception exception) when (exception is DllNotFoundException or BadImageFormatException)
        {
            string message = $"Arkiv's native library could not be loaded: there is no {LibraryFileName} beside the bindings, in the application's base " +
                $"directory, beside the executable or in the host's native library directories, the operating system's loader found none, and the " +
                $"package's '{library}' did not load: {LoaderReason(exception, library)}";
            throw exception is BadImageFormatException ? new BadImageFormatException(message, library, exception) : new DllNotFoundException(message, exception);
        }
    }

    /// <summary>The package's runtime identifier for this process: <c>&lt;os&gt;-&lt;architecture&gt;</c>.</summary>
    private static string RuntimeIdentifier()
    {
        string platform = OperatingSystem.IsLinux() ? "linux"
            : OperatingSystem.IsMacOS() ? "osx"
            : OperatingSystem.IsWindows() ? "win"
            : throw new PlatformNotSupportedException();
        return $"{platform}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
    }

    /// <summary>The loader's account of why <paramref name="path"/> did not load.</summary>
    /// <remarks>
    /// On Linux the runtime can leave the loader's reason (<c>dlerror</c>) out of the first failed load in a process. For
    /// a <see cref="DllNotFoundException"/> the loader is asked once more, directly, and gives its reason; any other
    /// failure is reported as it came.
    /// </remarks>
    private static string LoaderReason(Exception exception, string path)
    {
        if (exception is DllNotFoundException)
        {
            try
            {
                NativeLibrary.Free(NativeLibrary.Load(path));
            }
            catch (DllNotFoundException again)
            {
                return again.Message.TrimEnd();
            }
        }
        return exception.Message.TrimEnd();
    }

    /// <summary>
    /// Throws unless <paramref name="actual"/>, the version <paramref name="library"/> reports (null when it has no
    /// <c>arkiv_abi_version</c>, as libraries before versioning do not), is <see cref="AbiVersion"/>.
    /// </summary>
    internal static void EnsureAbi(uint? actual, string library)
    {
        if (actual == AbiVersion) return;
        string found = actual is { } version ? $"is of ABI version {version}" : "has no arkiv_abi_version export (it predates versioning)";
        throw new BadImageFormatException($"Arkiv's native library '{library}' {found}, but these bindings need ABI version {AbiVersion}.", library);
    }

    /// <summary>The library's functions, every one taken from the same loaded module.</summary>
    private sealed class Exports
    {
        public readonly delegate* unmanaged<byte*, nuint, byte*, nuint, byte**, nuint*, int> Open;
        public readonly delegate* unmanaged<ulong, void> Close;
        public readonly delegate* unmanaged<ulong, byte**, nuint*, int> Head;
        public readonly delegate* unmanaged<ulong, byte*, nuint, byte*, nuint, int, byte**, nuint*, int> ExecuteBlock;
        public readonly delegate* unmanaged<ulong, byte*, byte**, nuint*, int> Adopt;
        public readonly delegate* unmanaged<ulong, byte*, byte**, nuint*, int> Account;
        public readonly delegate* unmanaged<ulong, byte*, nuint, byte**, nuint*, int> Call;
        public readonly delegate* unmanaged<ulong, byte*, nuint, byte*, nuint, ulong, byte**, nuint*, int> Rpc;
        public readonly delegate* unmanaged<ulong, ulong, byte**, nuint*, int> PurgeKeys;
        public readonly delegate* unmanaged<ulong, byte*, nuint, byte**, nuint*, int> BuildBegin;
        public readonly delegate* unmanaged<ulong, byte*, nuint, byte*, byte**, nuint*, int> BuildApply;
        public readonly delegate* unmanaged<ulong, byte**, nuint*, int> BuildReportAccounts;
        public readonly delegate* unmanaged<ulong, byte**, nuint*, int> BuildFinish;
        public readonly delegate* unmanaged<ulong, void> BuildAbort;
        public readonly delegate* unmanaged<byte*, nuint, byte**, nuint*, int> StoreAccounts;
        private readonly delegate* unmanaged<byte*, nuint, void> _free;

        /// <summary>Gives a returned buffer back to the module that allocated it; made once, so a call allocates no delegate.</summary>
        private readonly Action<IntPtr, nuint> _release;

        /// <exception cref="BadImageFormatException">The module lacks one of the functions.</exception>
        public Exports(nint module, string library)
        {
            Open = (delegate* unmanaged<byte*, nuint, byte*, nuint, byte**, nuint*, int>)Export(module, library, "arkiv_open");
            Close = (delegate* unmanaged<ulong, void>)Export(module, library, "arkiv_close");
            _free = (delegate* unmanaged<byte*, nuint, void>)Export(module, library, "arkiv_free");
            Head = (delegate* unmanaged<ulong, byte**, nuint*, int>)Export(module, library, "arkiv_head");
            ExecuteBlock = (delegate* unmanaged<ulong, byte*, nuint, byte*, nuint, int, byte**, nuint*, int>)Export(module, library, "arkiv_execute_block");
            Adopt = (delegate* unmanaged<ulong, byte*, byte**, nuint*, int>)Export(module, library, "arkiv_adopt");
            Account = (delegate* unmanaged<ulong, byte*, byte**, nuint*, int>)Export(module, library, "arkiv_account");
            Call = (delegate* unmanaged<ulong, byte*, nuint, byte**, nuint*, int>)Export(module, library, "arkiv_call");
            Rpc = (delegate* unmanaged<ulong, byte*, nuint, byte*, nuint, ulong, byte**, nuint*, int>)Export(module, library, "arkiv_rpc");
            PurgeKeys = (delegate* unmanaged<ulong, ulong, byte**, nuint*, int>)Export(module, library, "arkiv_purge_keys");
            BuildBegin = (delegate* unmanaged<ulong, byte*, nuint, byte**, nuint*, int>)Export(module, library, "arkiv_build_begin");
            BuildApply = (delegate* unmanaged<ulong, byte*, nuint, byte*, byte**, nuint*, int>)Export(module, library, "arkiv_build_apply");
            BuildReportAccounts = (delegate* unmanaged<ulong, byte**, nuint*, int>)Export(module, library, "arkiv_build_report_accounts");
            BuildFinish = (delegate* unmanaged<ulong, byte**, nuint*, int>)Export(module, library, "arkiv_build_finish");
            BuildAbort = (delegate* unmanaged<ulong, void>)Export(module, library, "arkiv_build_abort");
            StoreAccounts = (delegate* unmanaged<byte*, nuint, byte**, nuint*, int>)Export(module, library, "arkiv_store_accounts");
            _release = Release;
        }

        private static nint Export(nint module, string library, string name) =>
            NativeLibrary.TryGetExport(module, name, out nint address)
                ? address
                : throw new BadImageFormatException($"Arkiv's native library '{library}' reports ABI version {AbiVersion} but has no {name} export.", library);

        private void Release(IntPtr ptr, nuint len) => _free((byte*)ptr, len);

        /// <summary>Copies the returned buffer out, gives it back to this module, and throws for any status but <see cref="ArkivStatus.Ok"/>.</summary>
        public byte[] Take(int status, byte* ptr, nuint len) => ArkivNative.Take(status, (IntPtr)ptr, len, _release);
    }

    private static void RequireLength(ReadOnlySpan<byte> value, int length, string what, string name)
    {
        if (value.Length != length) throw new ArgumentException($"{what} is {length} bytes, not {value.Length}.", name);
    }

    /// <summary>
    /// Copies the returned buffer out and throws for any status but <see cref="ArkivStatus.Ok"/>; <paramref name="free"/>
    /// gets the buffer back once, with the length the library gave, whether or not it could be copied.
    /// </summary>
    internal static byte[] Take(int status, IntPtr ptr, nuint len, Action<IntPtr, nuint> free)
    {
        byte[] bytes;
        try
        {
            bytes = len == 0 ? []
                : len <= (nuint)Array.MaxLength ? new ReadOnlySpan<byte>((void*)ptr, (int)len).ToArray()
                : throw new FormatException($"Arkiv's native library returned {len} bytes, more than an array holds");
        }
        finally
        {
            free(ptr, len);
        }
        return status == (int)ArkivStatus.Ok ? bytes : throw new ArkivNativeException((ArkivStatus)status, Encoding.UTF8.GetString(bytes));
    }

    /// <summary>
    /// Opens a chain from its genesis file (with <c>config.arkiv.golemdb</c>) over the GolemDB store in
    /// <paramref name="directory"/>, created and seeded with genesis when empty; null opens an in-memory store.
    /// </summary>
    /// <returns><c>handle (8) ‖ genesis state root (32) ‖ genesis block hash (32)</c>.</returns>
    /// <exception cref="DllNotFoundException">
    /// The library could not be loaded: the message names it and gives the loader's reason. This and the next apply to
    /// every call into the library; the first call meets them.
    /// </exception>
    /// <exception cref="BadImageFormatException">
    /// The library is not one these bindings can use: it could not be loaded as a library, it is of another ABI version
    /// than <see cref="AbiVersion"/>, it has no <c>arkiv_abi_version</c> export (it predates versioning), or it lacks one
    /// of the functions. Nothing is opened.
    /// </exception>
    public static byte[] Open(string genesisJson, string? directory)
    {
        byte[] genesis = Encoding.UTF8.GetBytes(genesisJson);
        byte[] dir = Encoding.UTF8.GetBytes(directory ?? string.Empty);
        Exports native = Native();
        fixed (byte* g = genesis)
        fixed (byte* d = dir)
        {
            byte* ptr;
            nuint len;
            int status = native.Open(g, (nuint)genesis.Length, d, (nuint)dir.Length, &ptr, &len);
            return native.Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Closes a handle from <see cref="Open"/>; it must not be used again. An unknown or already closed handle is ignored.
    /// The close waits for nothing: a call still running on the chain, and a build begun on it until it is finished or
    /// aborted, keep the store open, which closes once the last of them ends.
    /// </summary>
    public static void Close(ulong handle) => Native().Close(handle);

    /// <summary>The store's head.</summary>
    /// <returns>
    /// <c>commit number (8) ‖ latest block hash (32) ‖ state root (32) ‖ head commit's block hash (32)</c>. The latest block
    /// is the last one applied; the head commit's is the block the store's files hold, and so what a copy of them reopens
    /// at. They differ after blocks that changed nothing, which are kept in memory only.
    /// </returns>
    public static byte[] Head(ulong handle)
    {
        Exports native = Native();
        byte* ptr;
        nuint len;
        int status = native.Head(handle, &ptr, &len);
        return native.Take(status, ptr, len);
    }

    /// <summary>
    /// Executes a block (its RLP) on the store's head, given its transactions' senders (20 bytes each, in order), and when
    /// the state root reached is the header's, applies it as <paramref name="apply"/> says.
    /// </summary>
    /// <returns>
    /// The block's result: <c>state root (32) ‖ gas used (8) ‖ requests empty (1) ‖ receipts ‖ accounts written ‖
    /// entities touched</c>, as <c>native/arkiv-ffi/src/wire.rs</c> lays it out. For a commit or a hold the accounts and
    /// entities are read from the block's own state, so a held block reports what it will commit; a dry run leaves both
    /// sections empty.
    /// </returns>
    /// <exception cref="ArkivNativeException">
    /// <see cref="ArkivStatus.StateRootMismatch"/> (the message is the root reached); <see cref="ArkivStatus.InvalidBlock"/>
    /// when the block does not decode or Arkiv's executor finds it invalid (a transaction it refuses included);
    /// <see cref="ArkivStatus.NotOnHead"/> when the block's parent is not the head; <see cref="ArkivStatus.BadInput"/> for
    /// a bad handle, a sender list that is not 20 bytes per sender or not one sender per transaction, or another
    /// <paramref name="apply"/>; <see cref="ArkivStatus.Internal"/> for a local failure, not the block's: the executor's
    /// own error, reading or committing the store, or an execution that ran a transaction and sealed no state. Nothing is
    /// applied on any of them.
    /// </exception>
    /// <remarks>
    /// A block Arkiv charges nothing for (no transaction) changes no state and commits nothing, as on arkiv-reth; it
    /// becomes the head the next block builds on, in memory. After the process restarts the head is the last block that
    /// changed state, so the blocks applied since are applied again (each changes nothing). Held blocks are in memory
    /// too: after a restart they are executed again.
    /// </remarks>
    public static byte[] ExecuteBlock(ulong handle, ReadOnlySpan<byte> blockRlp, ReadOnlySpan<byte> senders, ArkivApply apply)
    {
        Exports native = Native();
        fixed (byte* b = blockRlp)
        fixed (byte* s = senders)
        {
            byte* ptr;
            nuint len;
            int status = native.ExecuteBlock(handle, b, (nuint)blockRlp.Length, s, (nuint)senders.Length, (int)apply, &ptr, &len);
            return native.Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Commits the block <paramref name="blockHash"/> (32 bytes), held by <see cref="ExecuteBlock"/>: it becomes the
    /// store's head, and every other block held at its height or below is dropped.
    /// </summary>
    /// <exception cref="ArkivNativeException">
    /// <see cref="ArkivStatus.NotOnHead"/> when the block is not held over the store's head (never held, dropped by an
    /// earlier adoption, or held before a restart): execute it again to apply it.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="blockHash"/> is not 32 bytes.</exception>
    public static void Adopt(ulong handle, ReadOnlySpan<byte> blockHash)
    {
        // The native side reads 32 bytes from the pointer, unchecked.
        RequireLength(blockHash, HashLength, "A block hash", nameof(blockHash));
        Exports native = Native();
        fixed (byte* h = blockHash)
        {
            byte* ptr;
            nuint len;
            int status = native.Adopt(handle, h, &ptr, &len);
            native.Take(status, ptr, len);
        }
    }

    /// <summary>An account at the head.</summary>
    /// <returns><c>exists (1) ‖ balance (32, big-endian) ‖ nonce (8)</c>.</returns>
    /// <exception cref="ArgumentException"><paramref name="address"/> is not 20 bytes.</exception>
    public static byte[] Account(ulong handle, ReadOnlySpan<byte> address)
    {
        // The native side reads 20 bytes from the pointer, unchecked.
        RequireLength(address, AddressLength, "An address", nameof(address));
        Exports native = Native();
        fixed (byte* a = address)
        {
            byte* ptr;
            nuint len;
            int status = native.Account(handle, a, &ptr, &len);
            return native.Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Runs a call without committing (<c>eth_call</c>, <c>eth_estimateGas</c>) on the committed head's state, under the
    /// block fields the request carries (its number included, which may simulate another block).
    /// </summary>
    /// <param name="handle">An open chain.</param>
    /// <param name="requestJson">
    /// The call, as JSON: <c>from, to, data, value, gas, gasPrice, nonce, blockNumber, timestamp, baseFee, blockGasLimit,
    /// beneficiary</c>, and <c>heldBlockHash</c> for a call at a block held over the head (<see cref="ArkivApply.Hold"/>),
    /// which is accepted only while that block is held there.
    /// </param>
    /// <returns>JSON: <c>{ status: success | revert | halt, gasUsed, output, error }</c>.</returns>
    /// <exception cref="ArkivNativeException">
    /// <see cref="ArkivStatus.NotOnHead"/> when <c>heldBlockHash</c> names a block not held over the head.
    /// </exception>
    public static byte[] Call(ulong handle, ReadOnlySpan<byte> requestJson)
    {
        Exports native = Native();
        fixed (byte* r = requestJson)
        {
            byte* ptr;
            nuint len;
            int status = native.Call(handle, r, (nuint)requestJson.Length, &ptr, &len);
            return native.Take(status, ptr, len);
        }
    }

    /// <summary>An <c>arkiv_*</c> JSON-RPC method answered at the head, numbered <paramref name="headNumber"/>.</summary>
    /// <returns>JSON holding <c>result</c> or <c>error</c>, as arkiv-reth answers.</returns>
    public static byte[] Rpc(ulong handle, string method, string parametersJson, ulong headNumber)
    {
        byte[] m = Encoding.UTF8.GetBytes(method);
        byte[] p = Encoding.UTF8.GetBytes(parametersJson);
        Exports native = Native();
        fixed (byte* mp = m)
        fixed (byte* pp = p)
        {
            byte* ptr;
            nuint len;
            int status = native.Rpc(handle, mp, (nuint)m.Length, pp, (nuint)p.Length, headNumber, &ptr, &len);
            return native.Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Every account of the GolemDB store in <paramref name="directory"/>, which must not be open in this process. The
    /// library's version is checked first, as for every call, so a library these bindings refuse never opens the store.
    /// </summary>
    /// <returns>20 bytes per account.</returns>
    public static byte[] StoreAccounts(string directory)
    {
        byte[] dir = Encoding.UTF8.GetBytes(directory);
        Exports native = Native();
        fixed (byte* d = dir)
        {
            byte* ptr;
            nuint len;
            int status = native.StoreAccounts(d, (nuint)dir.Length, &ptr, &len);
            return native.Take(status, ptr, len);
        }
    }

    /// <summary>The entity keys the protocol purge of block <paramref name="block"/> names, chosen at the head (its parent) as arkiv-reth chooses them.</summary>
    /// <returns>32 bytes per key.</returns>
    public static byte[] PurgeKeys(ulong handle, ulong block)
    {
        Exports native = Native();
        byte* ptr;
        nuint len;
        int status = native.PurgeKeys(handle, block, &ptr, &len);
        return native.Take(status, ptr, len);
    }

    /// <summary>Opens a build of the block whose header (RLP) is given; its parent must be the head.</summary>
    /// <returns>A session for <see cref="BuildApply"/> and <see cref="BuildReportAccounts"/>, then <see cref="BuildFinish"/> or <see cref="BuildAbort"/>.</returns>
    public static ulong BuildBegin(ulong handle, ReadOnlySpan<byte> headerRlp)
    {
        Exports native = Native();
        fixed (byte* h = headerRlp)
        {
            byte* ptr;
            nuint len;
            int status = native.BuildBegin(handle, h, (nuint)headerRlp.Length, &ptr, &len);
            byte[] session = native.Take(status, ptr, len);
            return session.Length == sizeof(ulong)
                ? BinaryPrimitives.ReadUInt64LittleEndian(session)
                : throw new FormatException($"Arkiv's native library returned a build session of {session.Length} bytes, not {sizeof(ulong)}");
        }
    }

    /// <summary>Applies one EIP-2718 transaction from <paramref name="sender"/> (20 bytes) to an open build.</summary>
    /// <returns>Its receipt: <c>success (1) ‖ cumulative gas (8) ‖ logs</c>.</returns>
    /// <exception cref="ArkivNativeException">
    /// <see cref="ArkivStatus.InvalidBlock"/> with the reason Arkiv's executor refused the transaction (or could not decode
    /// it): the build goes on without it. <see cref="ArkivStatus.BadInput"/> for an unknown or finished session, reported
    /// before the request reaches any build. Any other status comes from the build itself and is fatal: the build is over,
    /// its <see cref="BuildFinish"/> fails, and <see cref="BuildAbort"/> ends the session.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="sender"/> is not 20 bytes.</exception>
    public static byte[] BuildApply(ulong session, ReadOnlySpan<byte> tx, ReadOnlySpan<byte> sender)
    {
        // The native side reads 20 bytes from the pointer, unchecked.
        RequireLength(sender, AddressLength, "A transaction sender", nameof(sender));
        Exports native = Native();
        fixed (byte* t = tx)
        fixed (byte* s = sender)
        {
            byte* ptr;
            nuint len;
            int status = native.BuildApply(session, t, (nuint)tx.Length, s, &ptr, &len);
            return native.Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Makes the build's <see cref="BuildFinish"/> report every account its block wrote, with the values the sealed block
    /// holds, as an executed block's result does; a build not asked reports none.
    /// </summary>
    public static void BuildReportAccounts(ulong session)
    {
        Exports native = Native();
        byte* ptr;
        nuint len;
        int status = native.BuildReportAccounts(session, &ptr, &len);
        native.Take(status, ptr, len);
    }

    /// <summary>Finishes a build and seals its state without committing it; the session ends, whether or not it succeeds.</summary>
    /// <returns>
    /// The block's result, laid out as <see cref="ExecuteBlock"/>'s, whose root the block's header must carry: with the
    /// accounts the block wrote when <see cref="BuildReportAccounts"/> asked for them, and no entities.
    /// </returns>
    public static byte[] BuildFinish(ulong session)
    {
        Exports native = Native();
        byte* ptr;
        nuint len;
        int status = native.BuildFinish(session, &ptr, &len);
        return native.Take(status, ptr, len);
    }

    /// <summary>Abandons a build; the session ends. An unknown or finished session is ignored.</summary>
    public static void BuildAbort(ulong session) => Native().BuildAbort(session);
}
