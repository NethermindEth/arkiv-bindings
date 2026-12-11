// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using NUnit.Framework;

namespace Nethermind.Arkiv.Native.Test;

public class ArkivNativeTakeTests
{
    /// <summary>
    /// <c>Take</c> hands the buffer to the release callback it is given once, with the length the library gave: after a
    /// copy, with a failing status, and when it is longer than an array holds, which is refused before any byte is read.
    /// The callback here records the calls; that the bindings pass one that reaches the library's <c>arkiv_free</c> is not
    /// observed, since nothing outside the library can see a buffer freed.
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
}
