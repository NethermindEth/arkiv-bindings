// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using NUnit.Framework;

namespace Nethermind.Arkiv.Native.Test;

public class ArkivNativeTakeTests
{
    /// <summary>
    /// <c>Take</c> hands the buffer to the release callback it is given once, with the length the library gave: after a
    /// copy, with a failing status, and when it is longer than an array holds, which is refused before any byte is read.
    /// The callback here records the calls; <see cref="Gives_every_returned_buffer_back_to_the_library"/> covers the one
    /// the bindings pass, which reaches the library's <c>arkiv_free</c>.
    /// </summary>
    [Test]
    public void Releases_a_native_buffer_once_whatever_it_holds()
    {
        byte[] native = "bad"u8.ToArray();
        nuint huge = (nuint)Array.MaxLength + 1;
        List<(IntPtr, nuint)> freed = [];
        void Free(IntPtr ptr, nuint len) => freed.Add((ptr, len));
        GCHandle pin = GCHandle.Alloc(native, GCHandleType.Pinned);
        try
        {
            IntPtr ptr = pin.AddrOfPinnedObject();
            byte[] copy = ArkivNative.Take((int)ArkivStatus.Ok, ptr, 3, Free);
            ArkivNativeException failed = Assert.Throws<ArkivNativeException>(() => ArkivNative.Take((int)ArkivStatus.BadInput, ptr, 3, Free))!;
            Assert.Throws<FormatException>(() => ArkivNative.Take((int)ArkivStatus.Ok, ptr, huge, Free));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(copy, Is.EqualTo(native));
                Assert.That(failed.Status, Is.EqualTo(ArkivStatus.BadInput));
                Assert.That(failed.NativeMessage, Is.EqualTo("bad"));
                Assert.That(freed, Is.EqualTo(new[] { (ptr, (nuint)3), (ptr, (nuint)3), (ptr, huge) }));
            }
        }
        finally
        {
            pin.Free();
        }
    }

    /// <summary>
    /// Every buffer a call returns goes back, once, to the library that allocated it, through the bindings' own release:
    /// with success, with a failing status, with a length beyond an array and with no bytes. A library built here with
    /// the system's C compiler (<c>CC</c>, else <c>cc</c>) stands in for Arkiv's and counts the buffers given back and
    /// whether each came with the pointer and length it handed out; without a compiler the test is skipped.
    /// </summary>
    [Test]
    public void Gives_every_returned_buffer_back_to_the_library()
    {
        string root = ArkivNativeLoaderTests.NewDirectory();
        try
        {
            string library = Path.Combine(root, ArkivNative.LibraryFileName);
            BuildCountingLibrary(root, library);
            AssemblyLoadContext context = ArkivNativeLoaderTests.NewContext();
            try
            {
                Type native = ArkivNativeLoaderTests.Bindings(context, typeof(ArkivNative).Assembly.Location);
                ArkivNativeLoaderTests.Call(native, nameof(ArkivNative.Configure), library);
                byte[] Head(ulong shape) => (byte[])ArkivNativeLoaderTests.Call(native, nameof(ArkivNative.Head), shape)!;

                byte[] copied = Head(0);
                Exception failed = Assert.Catch(() => Head(1))!;
                Exception huge = Assert.Catch(() => Head(2))!;
                byte[] empty = Head(3);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(copied, Is.EqualTo("abc"u8.ToArray()));
                    // The bindings' copy in this load context has its own exception type: compare it by name.
                    Assert.That(failed.GetType().FullName, Is.EqualTo(typeof(ArkivNativeException).FullName));
                    Assert.That(failed.Message, Is.EqualTo("BadInput: bad"));
                    Assert.That(huge, Is.TypeOf<FormatException>());
                    Assert.That(empty, Is.Empty);
                    Assert.That(Count(library, "handed_out"), Is.EqualTo(4));
                    Assert.That(Count(library, "given_back"), Is.EqualTo(4), "every buffer was given back once");
                    Assert.That(Count(library, "given_back_as_handed_out"), Is.EqualTo(4), "with the pointer and length handed out");
                }
            }
            finally
            {
                context.Unload();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Stands in for <c>libarkiv_ffi</c>: it reports the bindings' ABI version, and <c>arkiv_head</c> hands out a buffer of
    /// the shape its handle names, which <c>arkiv_free</c> counts back. It has every other function the bindings take,
    /// which this test never calls.
    /// </summary>
    private const string CountingLibrary = """
        #include <stddef.h>
        #include <stdint.h>
        #include <stdlib.h>
        #include <string.h>

        static int handed_out, given_back, given_back_as_handed_out;
        static uint8_t *last;
        static size_t last_len;

        int count_handed_out(void) { return handed_out; }
        int count_given_back(void) { return given_back; }
        int count_given_back_as_handed_out(void) { return given_back_as_handed_out; }

        uint32_t arkiv_abi_version(void) { return ABI_VERSION; }

        void arkiv_free(uint8_t *ptr, size_t len)
        {
            given_back++;
            if (ptr == last && len == last_len) given_back_as_handed_out++;
            free(ptr);
        }

        /* 0: "abc" with success; 1: "bad" with BadInput (4); 2: a length beyond any array; 3: no bytes. */
        int32_t arkiv_head(uint64_t shape, uint8_t **ptr, size_t *len)
        {
            last = malloc(3);
            memcpy(last, shape == 1 ? "bad" : "abc", 3);
            last_len = shape == 2 ? SIZE_MAX : shape == 3 ? 0 : 3;
            handed_out++;
            *ptr = last;
            *len = last_len;
            return shape == 1 ? 4 : 0;
        }

        #define NOT_CALLED(name) void name(void) { abort(); }
        NOT_CALLED(arkiv_open)
        NOT_CALLED(arkiv_close)
        NOT_CALLED(arkiv_execute_block)
        NOT_CALLED(arkiv_adopt)
        NOT_CALLED(arkiv_account)
        NOT_CALLED(arkiv_call)
        NOT_CALLED(arkiv_rpc)
        NOT_CALLED(arkiv_purge_keys)
        NOT_CALLED(arkiv_build_begin)
        NOT_CALLED(arkiv_build_apply)
        NOT_CALLED(arkiv_build_report_accounts)
        NOT_CALLED(arkiv_build_finish)
        NOT_CALLED(arkiv_build_abort)
        NOT_CALLED(arkiv_store_accounts)
        """;

    /// <summary>Builds <see cref="CountingLibrary"/> into <paramref name="library"/>, or skips the test without a C compiler.</summary>
    private static void BuildCountingLibrary(string directory, string library)
    {
        string source = Path.Combine(directory, "counting.c");
        File.WriteAllText(source, CountingLibrary);
        string compiler = Environment.GetEnvironmentVariable("CC") is { Length: > 0 } cc ? cc : "cc";
        ProcessStartInfo start = new(compiler) { RedirectStandardError = true };
        foreach (string argument in (string[])[OperatingSystem.IsMacOS() ? "-dynamiclib" : "-shared", "-fPIC", $"-DABI_VERSION={ArkivNative.AbiVersion}u", "-o", library, source])
        {
            start.ArgumentList.Add(argument);
        }
        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch (Win32Exception)
        {
            process = null; // There is no such compiler.
        }
        if (process is null)
        {
            Assert.Ignore($"no C compiler ('{compiler}') to build a library that counts the buffers given back");
            return;
        }
        using (process)
        {
            string errors = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.That(process.ExitCode, Is.Zero, $"{compiler} could not build the counting library: {errors}");
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Counter();

    /// <summary>The counting library's <c>count_<paramref name="name"/></c>.</summary>
    private static int Count(string library, string name)
    {
        IntPtr handle = NativeLibrary.Load(library);
        try
        {
            return Marshal.GetDelegateForFunctionPointer<Counter>(NativeLibrary.GetExport(handle, $"count_{name}"))();
        }
        finally
        {
            NativeLibrary.Free(handle);
        }
    }
}
