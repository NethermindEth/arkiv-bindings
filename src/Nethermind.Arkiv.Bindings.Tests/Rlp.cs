// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Nethermind.Arkiv.Native.Test;

/// <summary>Just enough RLP to take a block apart into what the build calls take: its header and its transactions.</summary>
internal static class Rlp
{
    /// <summary>The items of the list <paramref name="list"/> encodes, each as its whole encoding.</summary>
    public static IReadOnlyList<byte[]> Items(ReadOnlySpan<byte> list)
    {
        (int length, int payload, bool isList) = Item(list);
        if (!isList) throw new FormatException("not an RLP list");
        ReadOnlySpan<byte> rest = list[payload..length];
        List<byte[]> items = [];
        while (!rest.IsEmpty)
        {
            int itemLength = Item(rest).Length;
            items.Add(rest[..itemLength].ToArray());
            rest = rest[itemLength..];
        }
        return items;
    }

    /// <summary>The bytes the string item <paramref name="item"/> encodes.</summary>
    public static byte[] Payload(ReadOnlySpan<byte> item)
    {
        (int length, int payload, bool isList) = Item(item);
        if (isList) throw new FormatException("not an RLP string");
        return item[payload..length].ToArray();
    }

    /// <summary>The unsigned integer the string item <paramref name="item"/> encodes, big-endian.</summary>
    public static ulong UInt(ReadOnlySpan<byte> item)
    {
        ulong value = 0;
        foreach (byte b in Payload(item)) value = value << 8 | b;
        return value;
    }

    /// <summary>
    /// A transaction as a block body's list holds it, in its EIP-2718 encoding: a legacy transaction is its list, a typed
    /// one the string that wraps its envelope.
    /// </summary>
    public static byte[] Transaction(byte[] item) => Item(item).IsList ? item : Payload(item);

    /// <summary>The item <paramref name="rlp"/> starts with: its whole length, where its payload starts, and whether it is a list.</summary>
    private static (int Length, int Payload, bool IsList) Item(ReadOnlySpan<byte> rlp)
    {
        byte prefix = rlp[0];
        return prefix switch
        {
            < 0x80 => (1, 0, false),
            <= 0xb7 => (1 + prefix - 0x80, 1, false),
            < 0xc0 => Long(rlp, prefix - 0xb7, isList: false),
            <= 0xf7 => (1 + prefix - 0xc0, 1, true),
            _ => Long(rlp, prefix - 0xf7, isList: true),
        };

        static (int, int, bool) Long(ReadOnlySpan<byte> rlp, int width, bool isList)
        {
            int length = 0;
            foreach (byte b in rlp.Slice(1, width)) length = length << 8 | b;
            return (1 + width + length, 1 + width, isList);
        }
    }
}
