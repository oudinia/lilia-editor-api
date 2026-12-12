#!/usr/bin/env python3
"""Does a PDF made with LILIA_PDF_FONTRES=obj differ from stock pdfTeX's only in the font resource names?

pdftex-fontres.patch names a font resource /F<object number> instead of /F<internal font number>. This check maps
stock's names to object numbers through the resource dictionaries (/F<k> <obj> 0 R), inflates every stream, and
compares the two files object by object, without what the names' lengths move: stream lengths, the offsets in an
object stream's header, the xref stream and startxref.
Usage: fontres-same.py stock.pdf patched.pdf   (exit 0 and "same but names" when they match)"""
import re
import sys
import zlib

OBJ = re.compile(rb"(\d+) 0 obj\s*(.*?)endobj", re.S)
STREAM = re.compile(rb"^(.*?)stream\r?\n(.*)\r?\n?endstream\s*$", re.S)
NAME = re.compile(rb"/F(\d+)(?![\w.])")
RES = re.compile(rb"/F(\d+)\s+(\d+) 0 R")


def objects(pdf):
    """{number: (dict text, inflated stream or None)}, with the objects inside object streams too."""
    out = {}
    for m in OBJ.finditer(pdf):
        n, body = int(m.group(1)), m.group(2)
        s = STREAM.match(body)
        if not s:
            out[n] = (body.strip(), None)
            continue
        d, data = s.group(1), s.group(2)
        if b"/FlateDecode" in d:
            data = zlib.decompressobj().decompress(data)
        if b"/XRef" in d:
            continue                                # offsets only
        d = re.sub(rb"/Length \d+", b"/Length ?", d)
        if b"/ObjStm" in d:
            first = int(re.search(rb"/First (\d+)", d).group(1))
            head = data[:first].split()
            nums = [int(x) for x in head[0::2]]
            offs = [int(x) for x in head[1::2]] + [len(data) - first]
            for i, k in enumerate(nums):
                out[k] = (data[first + offs[i]:first + offs[i + 1]].strip(), None)
            continue
        out[n] = (d.strip(), data)
    return out


def main():
    a, b = (open(p, "rb").read() for p in sys.argv[1:3])
    oa, ob = objects(a), objects(b)
    # stock's /F<k> -> /F<obj>, from its resource dictionaries
    names = {}
    for d, _ in oa.values():
        for k, obj in RES.findall(d):
            if names.setdefault(k, obj) != obj:
                sys.exit(f"stock /F{k.decode()} names two objects")
    ren = lambda t: NAME.sub(lambda m: b"/F" + names.get(m.group(1), b"?" + m.group(1)), t) if t is not None else None
    if set(oa) != set(ob):
        sys.exit(f"objects differ: {sorted(set(oa) ^ set(ob))[:10]}")
    bad = [n for n in sorted(oa) if (ren(oa[n][0]), ren(oa[n][1])) != ob[n]]
    if bad:
        sys.exit(f"{len(bad)} objects differ beyond the names, first {bad[:10]}")
    print(f"same but names ({len(oa)} objects, {len(names)} font names)")


if __name__ == "__main__":
    main()
