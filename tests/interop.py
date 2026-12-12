"""Compare projection results with released readers. Run from the repository root."""
import argparse
import base64
import datetime
import decimal
import hashlib
import json
import math
import os
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
from itertools import product

import pyarrow as pa
import pyarrow.compute as pc
import pyarrow.parquet as pq

ROOT = Path(__file__).resolve().parents[1]
FIXTURES = ROOT / "tests/Fixtures"
COMPATIBILITY = ROOT / "tests/Compatibility"
RUNNER = ROOT / "tests/Projection.Tests/bin/Release/net10.0/Projection.Tests.dll"


def run(*args, timeout=90):
    command = ["dotnet", str(RUNNER), *map(str, args)]
    result = subprocess.run(command, cwd=ROOT, text=True, capture_output=True, timeout=timeout,
                            env={**os.environ, "DOTNET_GCHeapHardLimit": "20000000"})
    if result.returncode:
        raise RuntimeError(f"{args[0]} {args[1]} failed\n{result.stdout}\n{result.stderr}")
    return result.stdout.strip()


def chunk_digest(stream, metadata):
    start = metadata.dictionary_page_offset if metadata.has_dictionary_page else metadata.data_page_offset
    stream.seek(start)
    remaining = metadata.total_compressed_size
    digest = hashlib.sha256()
    while remaining:
        block = stream.read(min(remaining, 65536))
        if not block:
            raise EOFError("Chunk ended early")
        digest.update(block)
        remaining -= len(block)
    return digest.hexdigest()


def same_values(left, right):
    if pa.types.is_floating(left.type):
        # Compare the validity mask and the native bytes, including NaN payloads and signed zeros.
        bits = pa.uint32() if left.type == pa.float32() else pa.uint64()
        return left.combine_chunks().view(bits).equals(right.combine_chunks().view(bits))
    return left.equals(right)


def same_table(left, right):
    return left.schema.equals(right.schema) and all(same_values(left[n], right[n]) for n in left.column_names)


def check(source, output, names, hashes=None):
    measure = json.loads(run("project", source, output, *reversed(names), timeout=240))
    comparisons, expected_cells = check_projection(source, output, names, hashes)
    cells = int(run("compare", source, output, *names, timeout=240))
    assert cells == expected_cells
    return comparisons, cells, measure


def check_projection(source, output, names, hashes=None):
    before, after = pq.ParquetFile(source), pq.ParquetFile(output)
    expected = [n for n in before.schema_arrow.names if n in names]
    assert after.schema_arrow.names == expected
    assert before.num_row_groups == after.num_row_groups
    assert before.metadata.num_rows == after.metadata.num_rows
    assert after.metadata.created_by == "KeelMatrix.ParquetPrune 0.1.0" and not after.metadata.metadata
    comparisons = 0
    position = 4
    with source.open("rb") as a, output.open("rb") as b:
        for g in range(after.num_row_groups):
            left = before.read_row_group(g, columns=expected)
            right = after.read_row_group(g)
            assert left.schema.equals(right.schema) and left.num_rows == right.num_rows
            for i, name in enumerate(expected):
                original_index = before.schema_arrow.names.index(name)
                original = before.metadata.row_group(g).column(original_index)
                projected = after.metadata.row_group(g).column(i)
                assert before.schema.column(original_index).equals(after.schema.column(i))
                assert same_values(left[name], right[name])
                assert original.total_uncompressed_size == projected.total_uncompressed_size
                assert original.total_compressed_size == projected.total_compressed_size
                assert original.compression == projected.compression
                assert original.encodings == projected.encodings
                start = original.dictionary_page_offset if original.has_dictionary_page else original.data_page_offset
                delta = position - start
                assert projected.dictionary_page_offset == (position if original.has_dictionary_page else None)
                assert projected.data_page_offset == (original.data_page_offset + delta if original.data_page_offset else 0)
                position += original.total_compressed_size
                assert not projected.has_column_index and not projected.has_offset_index
                if original.is_stats_set:
                    assert projected.is_stats_set
                    for key, value in original.statistics.to_dict().items():
                        other = projected.statistics.to_dict()[key]
                        if isinstance(value, float):
                            assert struct.pack("!d", value) == struct.pack("!d", other)
                        else:
                            assert value == other
                else:
                    assert not projected.is_stats_set
                actual = chunk_digest(b, projected)
                assert actual == chunk_digest(a, original)
                if hashes is not None:
                    assert actual == hashes[g, name]
                comparisons += 1
    assert position + after.metadata.serialized_size + 8 == output.stat().st_size
    return comparisons, before.metadata.num_rows * len(names)


def write_groups(writer, table, groups, **options):
    with pq.ParquetWriter(writer, table.schema, **options) as out:
        start = 0
        for count in groups:
            out.write_table(table.slice(start, count))
            start += count


def layouts(directory):
    cases, references = [], []

    def add(table, groups, name, width=None, bits=None, signed=False, form="writer", **options):
        writer = directory / f"{len(cases)}.writer"
        if groups == [0] and not options:
            pq.write_table(table, writer)
        else:
            write_groups(writer, table, groups, **options)
        cases.append(dict(Writer=writer.name, Field=name, Width=width, Bits=bits, Signed=signed, Form=form))
        references.append((table, groups, options.get("store_schema", True), bool(options.get("use_dictionary", True))))

    def pair(first, second, nullable):
        schema = pa.schema([pa.field(name, values.type, nullable=nullable) for name, values in (first, second)])
        return pa.Table.from_arrays([first[1], second[1]], schema=schema)

    for nullable, arrow in product([False, True], repeat=2):
        for signed, bits in product([False, True], [8, 16, 32, 64]):
            typ = getattr(pa, ("int" if signed else "uint") + str(bits))()
            forms = ["legacy", "modern", "both"]
            if signed and bits >= 32:
                forms.append("writer")  # unannotated INT32 / INT64
            for form, width in product(forms, [None, 1, 3, bits]):
                values = [0, 1, 2, 3] if width != 1 else [0, -1 if signed else 1, 0, 0]
                if nullable:
                    values[2] = None
                table = pair(("subject", pa.array(values, typ)), ("control", pa.array([7, 8, 9, 10])), nullable)
                add(table, [4], "subject", width, bits, signed, form, store_schema=arrow)
        for typ, width, value in [(pa.bool_(), 1, True), (pa.float32(), 32, 1.5), (pa.float64(), 64, 1.5),
                                  (pa.string(), 16, "é"), (pa.binary(), 16, b"ab"), (pa.binary(2), 2, b"ab")]:
            values = pa.array([value, None if nullable else value], typ)
            add(pair(("subject", values), ("control", pa.array([1, 2])), nullable), [2], "subject", width, store_schema=arrow)
    widths = len(cases)

    def flags(rows, nullable):
        values = [True, None if nullable else False, False, False, True, True][:rows]
        ids = [0, None if nullable else 1, 3, 2, 1, 0][:rows]
        return pair(("flag", pa.array(values, pa.bool_())), ("id", pa.array(ids, pa.int64())), nullable)

    add(flags(0, True), [0], "id")  # unmodified PyArrow defaults
    for nullable, arrow, dictionary, codec in product([False, True], [False, True], [False, True],
                                                       ["NONE", "snappy", "gzip", "zstd"]):
        for groups in ([0], [0, 0], [0, 3], [3, 0], [3, 0, 3], [0, 0, 3], [3, 0, 0], [3, 0, 0, 3],
                       [0, 0, 3, 0, 0, 3, 0, 0]):
            mixed = len(groups) == 8
            options = dict(use_dictionary=dictionary)
            if mixed:
                # Parquet.Net 6.1.0 cannot decode the writer's V2 RLE Boolean pages.
                options = dict(data_page_version="2.0", column_encoding={"flag": "PLAIN"},
                               use_dictionary=["id"] if dictionary else False)
            add(flags(sum(groups), nullable), groups, "id", 3 if mixed else None, store_schema=arrow, compression=codec, **options)

    (directory / "layouts.json").write_text(json.dumps(cases), encoding="utf-8")
    decoded = int(run("layouts", directory, timeout=240))
    chunks = cells = 0
    for index, (case, (table, groups, arrow, dictionary)) in enumerate(zip(cases, references, strict=True)):
        source = directory / f"{index}.parquet"
        with pq.ParquetFile(source) as before:
            assert before.read().equals(table), case
            assert (b"ARROW:schema" in (before.metadata.metadata or {})) == arrow
            assert [before.metadata.row_group(g).num_rows for g in range(before.num_row_groups)] == groups
            field = before.schema.column(table.schema.get_field_index(case["Field"]))
            assert field.length == (case["Width"] or 0), case
            if index >= widths:
                for g, count in enumerate(groups):
                    if count == 0:
                        flag = before.metadata.row_group(g).column(0)
                        assert flag.num_values == flag.total_compressed_size == flag.total_uncompressed_size == 0
                        assert flag.data_page_offset == 0 and not flag.has_dictionary_page
                        integer = before.metadata.row_group(g).column(1)
                        assert integer.has_dictionary_page == dictionary and integer.data_page_offset == 0
                        assert (integer.total_compressed_size > 0) == dictionary
        for label in [*table.column_names, "all"]:
            names = table.column_names if label == "all" else [label]
            n, m = check_projection(source, directory / f"{index}-{label}.out", names)
            chunks += n
            cells += m
    assert decoded == cells
    print(f"{widths} length and {len(cases)-widths} empty-group files, {3*len(cases)} projections, "
          f"{chunks} chunk hashes, {cells} cells compared", flush=True)

    # Keep default V2 RLE Boolean coverage using PyArrow and chunk checks.
    # Read the projected IDs again against a separately written integer-only file.
    source, reference, output = (directory / name for name in ("v2.parquet", "ids.parquet", "selected.parquet"))
    for groups in ([0, 3], [3, 0], [3, 0, 3], [3, 0, 0, 3]):
        table = flags(sum(groups), True)
        write_groups(source, table, groups, data_page_version="2.0")
        write_groups(reference, table.select(["id"]), groups, compression="NONE", store_schema=False)
        for names in (["flag"], ["id"], ["flag", "id"]):
            run("project", source, output, *names)
            check_projection(source, output, names)
            assert pq.read_table(output).equals(table.select(names))
            if names == ["id"]:
                assert int(run("compare", reference, output, "id")) == sum(groups)
    print("12 V2 RLE projections and four independent integer references passed", flush=True)


def adjacent_pair(directory):
    # Insert only distinct_count and nan_count into the pinned writer's statistics.
    # The files differ by one byte and have identical, readable pages.
    adjacent = struct.unpack("<f", bytes.fromhex("0100803f"))[0]
    table = pa.table({"x": pa.array([1, adjacent, adjacent], pa.float32()), "id": [1, 2, 3]})
    writer = directory / "adjacent.writer"
    pq.write_table(table, writer, store_schema=False, use_dictionary=False)
    raw = writer.read_bytes()
    start = len(raw) - 8 - struct.unpack("<I", raw[-8:-4])[0]
    footer = raw[start:-8]
    stats = bytes.fromhex("18040100803f18040000803f160028040100803f18040000803f111100")
    assert footer.count(stats) == 1
    for count, digest in [(2, "55aca215008521a3eb13e592ffc152976e995352a22e8e9884873367cc8bc43d"),
                          (3, "3673c3578ba3ae70e1917ad07c2583bae0727eb0313c241119f11986b8b0ceef")]:
        counted = stats[:14] + bytes([0x16, 2 * count, 0x18]) + stats[15:-1] + bytes.fromhex("160000")
        modified = footer.replace(stats, counted)
        data = raw[:start] + modified + struct.pack("<I", len(modified)) + b"PAR1"
        assert len(data) == 433 and hashlib.sha256(data).hexdigest() == digest
        path = directory / f"float{count}.writer"
        path.write_bytes(data)
        yield path, table, count


def floating_cases(add):
    for typ, bits, one, sign, inf in [(pa.float32(), pa.uint32(), 0x3f800000, 1 << 31, 0x7f800000),
                                      (pa.float64(), pa.uint64(), 0x3ff0000000000000, 1 << 63, 0x7ff0000000000000)]:
        def encoded(value):
            return base64.b64encode(value.to_bytes(typ.byte_width, "little")).decode("ascii")

        def bounds(low, high, count, nans, nulls=0):
            stats = dict(DistinctCount=count, NullCount=nulls, NanCount=nans)
            if low is not None:
                stats.update(Min=encoded(low), MinValue=encoded(low), IsMinValueExact=True)
            if high is not None:
                stats.update(Max=encoded(high), MaxValue=encoded(high), IsMaxValueExact=True)
            return stats

        def table(values):
            return pa.table({"x": pa.array(values, bits).view(typ), "id": list(range(1, len(values) + 1))})

        # Each closed list contains every possible non-NaN encoding and one repeat.
        normal = sign - inf
        for codes in ([one, one + 1], [one - 1, one], [one, one + 1, one + 2],
                      [one, one + 1, one + 2, one + 3, one + 4], [inf - 1, inf], [inf],
                      [1, 2], [normal - 1, normal], [sign, 0, 1], [sign | 1, sign, 0, 1], [sign, 0]):
            for window in (codes, [n ^ sign for n in reversed(codes)]):
                data = table([*window, window[-1]])
                low = None if window == [sign | inf] else window[0]
                high = None if window == [inf] else window[-1]
                for invalid in (False, True):
                    stats = bounds(low, high, len(window) + int(invalid), 0)
                    add(data, [len(data)], 3, invalid=invalid, bounds=stats, store_schema=False, use_dictionary=False)

        nan = inf | (normal >> 1) | 1
        for payloads, declared in [([nan], None), ([nan], 1), ([nan, nan], 2), ([nan, nan + 1], 2)]:
            values = [one, one + 1, *payloads]
            if declared is not None:
                values.append(one)
            data = table(values)
            distinct = len(set(values))
            add(data, [len(data)], typ.bit_width, bounds=bounds(one, one + 1, distinct, declared), use_dictionary=False)
            if len(set(payloads)) == len(payloads):
                # The missing-count twin is feasible with a NaN. Explicit zero rules that out.
                excess = distinct if declared is None else distinct + 1
                add(data, [len(data)], typ.bit_width, invalid=True,
                    bounds=bounds(one, one + 1, excess, declared or 0), use_dictionary=False)

        groups = [0, 2, 0, 0, 4, 0]
        mixed = table([one, one, one, None, one + 1, one + 1])
        mixed = mixed.add_column(1, "flag", pa.array([True, False] * 3))
        for group, stats, invalid in [(4, bounds(one, one + 1, 2, 0, 1), False),
                                      (4, bounds(one, one + 1, 3, 0, 1), True),
                                      (4, bounds(one, one + 1, 4, 0, 1), True),
                                      (1, bounds(one, one, 2, 0), True),
                                      (3, bounds(None, None, 1, 0), True)]:
            add(mixed, groups, None, bounds=stats, group=group, invalid=invalid, use_dictionary=["id"])


def widths(directory):
    cases, references = [], []

    def add(table, groups, width, *, discard=False, invalid=False, bounds=None, other=None, group=None, **options):
        writer = directory / f"{len(cases)}.writer"
        write_groups(writer, table, groups, store_decimal_as_integer=True, **options)
        cases.append(dict(Writer=writer.name, Field="x", Form="writer", Width=width, OtherField=other,
                          DiscardOnly=discard, Invalid=invalid, Bounds=bounds, BoundsGroup=group))
        if pa.types.is_duration(table["x"].type) and not options.get("store_schema", True):
            table = table.set_column(0, "x", table["x"].cast(pa.int64()))
        references.append((table, groups))

    for path, table, count in adjacent_pair(directory):
        cases.append(dict(Writer=path.name, Field="x", Form="writer", Width=None, OtherField=None,
                          Invalid=count == 3, DiscardOnly=False))
        references.append((table, [3]))

    floating_cases(add)
    types = [pa.date32(), pa.time32("ms"), pa.time64("us"), pa.timestamp("us"),
             pa.decimal128(9, 0), pa.decimal128(18, 0)]
    for typ, arrow in product(types + [pa.int64(), pa.duration("us")], [False, True]):
        table = pa.table({"x": pa.array([0, 100], typ), "id": [1, 2]})
        discard = typ in types or (pa.types.is_duration(typ) and arrow)
        for width in (None, 8, 3):
            add(table, [0, 2], width, discard=discard, invalid=width == 3, store_schema=arrow)
            if typ == pa.date32() and not arrow:
                add(table, [2], width, discard=True, invalid=width == 3, store_schema=False)

    def encoded(value):
        return base64.b64encode(value).decode("ascii")

    for typ in types + [pa.binary(), pa.string()]:
        numeric = typ in types
        values = [0, 3] if numeric else [b"b", b"c"]
        table = pa.table({"x": pa.array(values, typ), "flag": [True, False], "id": [1, 2]})
        if numeric:
            outside = (90).to_bytes(4 if typ in (types[0], types[1], types[4]) else 8, "little")
        else:
            outside = bytes([255, 254]) if typ == pa.binary() else bytes([194, 128])
        for invalid in (False, True):
            bounds = dict(MinValue=encoded(outside), IsMinValueExact=False) if invalid else None
            add(table, [0, 1, 0, 1, 0], 3 if numeric else 8, discard=numeric, invalid=invalid, bounds=bounds)
        if not numeric:
            for lower, upper, distinct, invalid in [(b"ab", b"az", None, True), (b"ab", b"c", 2, False),
                                                    (b"ab", b"b", 2, True), (b"ab", b"b", 1, False)]:
                table = pa.table({"x": pa.array([b"b", b"b" if upper == b"b" else b"c"], typ), "id": [1, 2]})
                bounds = dict(MinValue=encoded(lower), MaxValue=encoded(upper), DistinctCount=distinct,
                              IsMinValueExact=False, IsMaxValueExact=False, NullCount=0)
                add(table, [2], 8, invalid=invalid, bounds=bounds, store_schema=False, use_dictionary=False)

    for nullable, arrow, version, codec in product([False, True], [False, True], ["1.0", "2.0"],
                                                   ["NONE", "snappy", "gzip", "zstd"]):
        fields = [pa.field(name, typ, nullable=nullable, metadata=None if arrow else {b"PARQUET:field_id": str(i).encode()})
                  for i, (name, typ) in enumerate([("x", pa.int64()), ("flag", pa.bool_()), ("u", pa.uint16())], 1)]
        values = [[-4, 3, 2, 1, 0, -1], [True, False, True, False, True, False], [7, 0, 1, 2, 3, 4]]
        if nullable:
            for column in values:
                column[3] = None
        table = pa.Table.from_arrays(values, schema=pa.schema(fields))
        add(table, [0, 0, 2, 0, 0, 4, 0, 0], 3, other="u", store_schema=arrow, compression=codec,
            use_dictionary=["x" if arrow else "u"], column_encoding={"flag": "PLAIN"},
            write_page_index=nullable, data_page_version=version)

    (directory / "layouts.json").write_text(json.dumps(cases), encoding="utf-8")
    decoded = int(run("layouts", directory, timeout=240))
    projections = malformed = unsupported = chunks = cells = filters_checked = 0
    for index, (case, (table, groups)) in enumerate(zip(cases, references, strict=True)):
        source = directory / f"{index}.parquet"
        with pq.ParquetFile(source) as before:
            assert [before.metadata.row_group(g).num_rows for g in range(before.num_row_groups)] == groups
            assert before.schema.column(0).length == (case["Width"] or 0)
            if case["OtherField"]:
                assert before.schema.column(2).length == 3
            if not case["Invalid"]:
                assert same_table(before.read(), table), case
        for mask in range(1, 1 << len(table.column_names)):
            names = [name for i, name in enumerate(table.column_names) if mask & (1 << i)]
            if case["Invalid"]:
                malformed += 1
                continue
            if case["DiscardOnly"] and "x" in names:
                unsupported += 1
                continue
            label = "all" if names == table.column_names else "-".join(names)
            output = directory / f"{index}-{label}.out"
            n, m = check_projection(source, output, names)
            chunks += n
            cells += m
            projections += 1
            for name in names:
                if name == "flag":
                    continue
                target = table[name][0].as_py()
                rows = table.select(names).filter(pc.equal(table[name], table[name][0]))
                assert same_table(pq.read_table(output, filters=[(name, "=", target)]), rows), (case, name)
                filters_checked += 1
    assert cells == decoded
    print(f"{len(cases)} width files, {projections} projections, {malformed} malformed and {unsupported} unsupported "
          f"refusals, {chunks} chunk hashes, {cells} cells, {filters_checked} filters", flush=True)


def filters(directory):
    source = directory / "writer.parquet"
    output = directory / "selected.parquet"
    for codec, version, dictionary, floating in [
        ("NONE", "1.0", False, True), ("snappy", "2.0", True, True),
        ("snappy", "1.0", False, False), ("gzip", "1.0", False, False),
        ("zstd", "1.0", False, False), ("zstd", "2.0", True, False),
    ]:
        value = 1.25 if floating else 7
        table = pa.table({"subject": pa.array([value] * 4, type=pa.float64() if floating else pa.int32()),
                          "control": [10, 11, 20, 20]})
        pq.write_table(table, source, compression=codec, data_page_version=version, use_dictionary=dictionary,
                       row_group_size=2, store_schema=False)
        if not floating and version == "1.0":
            assert pq.ParquetFile(source).metadata.row_group(1).column(0).total_uncompressed_size == 61
        run("writer-controls", source, directory)
        for counts in (("counted", "implicit", "older") if floating else ("counted", "implicit")):
            reference = directory / f"{counts}.parquet"
            for name, predicates in [("subject", [(value, 4), (99, 0)]), ("control", [(20, 2), (99, 0)])]:
                check(reference, output, [name])
                run("check-footer", reference, output, name)
                with pq.ParquetFile(output) as projected:
                    rows = [row for g in range(projected.num_row_groups) for row in projected.read_row_group(g).to_pylist()]
                assert rows == table.select([name]).to_pylist()
                for target, count in predicates:
                    expected = [row for row in rows if row[name] == target]
                    actual = pq.read_table(output, filters=[(name, "==", target)]).to_pylist()
                    assert len(expected) == count and actual == expected, (codec, version, counts, name, target, expected, actual)
    print("28 writer projections: metadata, retained bytes, both readers and 56 equality filters passed", flush=True)
    text_filters(directory)


def text_filters(directory):
    source = directory / "text.parquet"
    output = directory / "selected.parquet"
    table = pa.table({"subject": ["café"] * 4, "control": [10, 11, 20, 21]})
    for version in ["1.0", "2.0"]:
        pq.write_table(table, source, compression="snappy", data_page_version=version,
                       row_group_size=2, store_schema=False)
        run("writer-controls", source, directory)
        for reference in [source, directory / "compact.parquet"]:
            for names in [["subject"], ["control"], ["subject", "control"]]:
                check(reference, output, names)
                if len(names) == 1:
                    run("check-footer", reference, output, names[0])
                with pq.ParquetFile(output) as projected:
                    rows = [row for g in range(2) for row in projected.read_row_group(g).to_pylist()]
                    if "subject" in names:
                        stats = projected.metadata.row_group(1).column(0).statistics
                        bounds = ("café", "café") if reference == source else ("caf", "cb")
                        assert (stats.min, stats.max) == bounds
                assert rows == table.select(names).to_pylist()
                for name, target, count in [("subject", "café", 4), ("subject", "absent", 0), ("control", 21, 1)]:
                    if name in names:
                        decoded = [row for row in rows if row[name] == target]
                        filtered = pq.read_table(output, filters=[(name, "==", target)]).to_pylist()
                        assert len(decoded) == count and filtered == decoded, (version, reference.name, names, target, decoded, filtered)
    print("SNAPPY V1/V2 text: exact and shortened bounds, four ordered matches, absent text and sibling IDs passed", flush=True)


def standard(directory):
    historical = json.loads((COMPATIBILITY / "chunk-hashes.json").read_text())
    cases = sorted({r["fixture"] for r in historical} | {"empty-no-rowgroups"})
    counts = [0, 0]
    for name in cases:
        source = FIXTURES / (name + ".parquet")
        if not source.exists():
            source = COMPATIBILITY / source.name
        hashes = {(r["rowgroup"], r["column"]): r["sha256"] for r in historical if r["fixture"] == name}
        keep = list(dict.fromkeys(column for _, column in hashes)) or ["id"]
        chunks, cells, _ = check(source, directory / (name + ".out"), keep, hashes)
        counts[0] += chunks
        counts[1] += cells
    assert counts == [len(historical), 600105], counts
    print(f"Historical output controls: {counts[0]} chunk hashes, {counts[1]} decoded cells", flush=True)
    subset_controls(directory)
    parser_controls(directory)

    types = [pa.bool_(), pa.int8(), pa.uint8(), pa.int16(), pa.uint16(), pa.int32(), pa.uint32(),
             pa.int64(), pa.uint64(), pa.float32(), pa.float64(), pa.string(), pa.binary(), pa.binary(4)]
    cols = {}
    for i, typ in enumerate(types):
        if pa.types.is_floating(typ):
            values = [-0.0, 0.0, float("nan"), math.inf, -math.inf, None]
        elif pa.types.is_integer(typ):
            bits = typ.bit_width
            signed = pa.types.is_signed_integer(typ)
            values = [-(1 << (bits - 1)) if signed else 0, 1, (1 << (bits - 1 if signed else bits)) - 1, None]
        elif pa.types.is_boolean(typ):
            values = [True, False, None]
        elif pa.types.is_string(typ):
            values = ["", "é", "e\u0301", None]
        else:
            values = [b"abcd", b"\0\0\0\0", None]
        cols[f"f{i}"] = pa.array((values * 24)[:24], type=typ)
    table = pa.table(cols)
    for codec in ["NONE", "snappy", "gzip", "zstd"]:
        for page in ["1.0", "2.0"]:
            src = directory / f"{codec}-{page}.parquet"
            pq.write_table(table, src, compression=codec, data_page_version=page,
                           use_dictionary=page == "1.0", column_encoding={"f0": "PLAIN"} if page == "2.0" else None,
                           store_schema=True, row_group_size=7, write_page_index=True)
            check(src, directory / "out.parquet", list(cols))
    keep = pa.array([1, 2, 3])
    removed = {"decimal": pa.array([decimal.Decimal("2.00")] * 3),
               "date": pa.array([datetime.date(2025, 1, 1)] * 3),
               "time": pa.array([datetime.time(2, 15)] * 3),
               "stamp": pa.array([datetime.datetime(2025, 1, 1)] * 3)}
    for name, column in removed.items():
        src = directory / (name + ".parquet")
        pq.write_table(pa.table({"id": keep, name: column}), src)
        check(src, directory / "out.parquet", ["id"])
        run("refuse", src, "UnsupportedProfile", name)
    for unit, per_second in [("s", 1), ("ms", 1000), ("us", 10**6), ("ns", 10**9)]:
        day = 86400 * per_second
        duration = pa.array([-1, 0, day, day + 1], type=pa.duration(unit))
        src = directory / "duration.parquet"
        pq.write_table(pa.table({"subject": duration, "control": [1, 2, 3, 4]}), src, row_group_size=2)
        check(src, directory / "out.parquet", ["control"])
        run("refuse", src, "UnsupportedProfile", "subject")
        run("writer-controls", src, directory)
    src = directory / "int96.parquet"
    pq.write_table(pa.table({"id": keep, "old": removed["stamp"]}), src, use_deprecated_int96_timestamps=True)
    check(src, directory / "out.parquet", ["id"])
    run("refuse", src, "UnsupportedProfile", "old")
    for key in ["pandas", "avro.schema", "custom-sensitive-marker"]:
        table = pa.table({"id": keep}).replace_schema_metadata({key: "sensitive-test-value"})
        pq.write_table(table, src)
        run("refuse", src, "UnsupportedProfile", "id")
    for typ in [pa.list_(pa.int32()), pa.struct([("nested", pa.int32())])]:
        pq.write_table(pa.table({"id": keep, "drop": pa.nulls(3, typ)}), src)
        run("refuse", src, "UnsupportedProfile", "id")
    for codec in ["brotli", "lz4"]:
        pq.write_table(pa.table({"id": keep}), src, compression=codec)
        run("refuse", src, "UnsupportedProfile", "id")
    f = pa.field("id", pa.int64(), metadata={"ARROW:extension:name": "sensitive-test"})
    pq.write_table(pa.Table.from_arrays([keep], schema=pa.schema([f])), src)
    run("refuse", src, "UnsupportedProfile", "id")
    print("Scalar, codec, page, omitted-column and metadata cases passed", flush=True)


def subset_controls(directory):
    # These saved outputs supply the values, nullability and group boundaries.
    # Re-encode a full input so that every projection actually skips a middle column.
    for name in ["scalars-arrow", "scalars-no-arrow", "required", "snappy", "gzip", "zstd"]:
        with pq.ParquetFile(COMPATIBILITY / (name + ".parquet")) as seed:
            names = seed.schema_arrow.names
            schema = seed.schema_arrow.insert(1, pa.field("omit", pa.int32(), nullable=False))
            source = directory / (name + "-full.parquet")
            codec = seed.metadata.row_group(0).column(0).compression
            page = "2.0" if name in ("scalars-arrow", "required", "zstd") else "1.0"
            with pq.ParquetWriter(source, schema, compression=codec, store_schema=name != "scalars-no-arrow",
                                  data_page_version=page, use_dictionary=page == "1.0",
                                  column_encoding={"bool": "PLAIN"} if name == "scalars-arrow" else None) as writer:
                for group in range(seed.num_row_groups):
                    values = seed.read_row_group(group)
                    omitted = pa.array(range(values.num_rows), type=pa.int32())
                    writer.write_table(values.add_column(1, schema.field("omit"), omitted))
            chunks, cells, _ = check(source, directory / (name + "-subset.parquet"), names)
            assert chunks == seed.num_row_groups * len(names) and cells == seed.metadata.num_rows * len(names)
            print(f"{name} subset: {chunks} retained chunk hashes, {cells} decoded cells", flush=True)


def parser_controls(directory):
    marker = "conformance_field_marker"
    table = pa.table({marker: ["a", "b"], "id": [1, 2]})
    source = directory / "parser-control.parquet"

    def accept_source():
        for name in table.column_names:
            check(source, directory / "parser-projection.parquet", [name])

    def reject(case, path, category):
        for name in table.column_names:
            assert run("refuse", path, category, name) == category, (case, name)
        print(f"{case}: {category} for both selections, fixed diagnostic and zero output", flush=True)

    # A metadata-only file has exactly the declared footer between its two sentinels.
    pq.write_metadata(table.schema, source)
    accept_source()
    original = source.read_bytes()
    assert struct.unpack_from("<I", original, len(original) - 8)[0] == len(original) - 12
    truncated = directory / "truncated-footer.parquet"
    truncated.write_bytes(original[:-9] + original[-8:])
    reject("truncated declared footer", truncated, "InvalidFile")

    # Locate the writer's Compact Protocol fields using the unique column name.
    # The schema declares UTF8 plus a STRING union; the chunk declares codec NONE.
    pq.write_table(table, source, compression="NONE", store_schema=False)
    accept_source()
    original = source.read_bytes()
    footer_length = struct.unpack_from("<I", original, len(original) - 8)[0]
    footer_start = len(original) - 8 - footer_length
    footer = original[footer_start:-8]
    for case, known, unknown in [
        ("unknown logical annotation", b"\x25\x00\x4c\x1c\x00", b"\x25\x00\x4c\x0c\x7e\x00"),
        ("unknown compression codec", b"\x15\x00", b"\x15\x7e"),
    ]:
        anchor = marker.encode("ascii")
        assert footer.count(anchor + known) == 1
        changed = footer.replace(anchor + known, anchor + unknown)
        path = directory / (case + ".parquet")
        path.write_bytes(original[:footer_start] + changed + struct.pack("<I", len(changed)) + original[-4:])
        reject(case, path, "UnsupportedProfile")

    def write_schema(path, envelope):
        with pq.ParquetWriter(path, table.schema, store_schema=False) as writer:
            writer.add_key_value_metadata({"ARROW:schema": base64.b64encode(envelope)})
            writer.write_table(table)

    envelope = table.schema.serialize().to_pybytes()
    write_schema(source, envelope)
    accept_source()
    assert struct.unpack_from("<iI", envelope) == (-1, len(envelope) - 8)
    # An IPC schema root outside its message, then a field-name vector ending past it.
    root = bytearray(envelope)
    struct.pack_into("<I", root, 8, len(root) - 8)
    vector = bytearray(envelope)
    field_name = marker.encode("ascii")
    assert vector.count(field_name) == 1
    start = vector.index(field_name)
    assert struct.unpack_from("<I", vector, start - 4)[0] == len(field_name)
    struct.pack_into("<I", vector, start - 4, len(vector) - start + 1)
    nested = pa.schema([(marker, pa.list_(pa.string())), ("id", pa.int64())]).serialize().to_pybytes()
    for case, value, category in [("Arrow root offset", root, "InvalidFile"),
                                  ("Arrow field-name vector extent", vector, "InvalidFile"),
                                  ("Arrow nested child", nested, "UnsupportedProfile")]:
        path = directory / (case + ".parquet")
        write_schema(path, value)
        reject(case, path, category)


def limits(directory):
    for columns, groups, allowed in [(1024, 16, True), (1025, 1, False), (1024, 17, False),
                                     (1, 4096, True), (1, 4097, False)]:
        src = directory / "wide.parquet"
        sample = pa.array(range(groups), type=pa.int64())
        pq.write_table(pa.table({f"c{i}": sample for i in range(columns)}), src, row_group_size=1, compression="zstd")
        if allowed:
            # Reading 4096 independent groups is covered by the library projection and reader footer.
            out = directory / "thin.parquet"
            m = json.loads(run("project", src, out, "c0"))
            assert pq.read_table(out).column(0).combine_chunks().equals(sample)
            assert pq.ParquetFile(out).num_row_groups == groups
            print(f"{columns} columns x {groups} groups; footer={pq.ParquetFile(src).metadata.serialized_size}; {m}", flush=True)
        else:
            run("refuse", src, "LimitExceeded", "c0")
    for n in [4096, 4097]:
        src = directory / "names.parquet"
        pq.write_table(pa.table({"x"*n: [1], "id": [2]}), src)
        if n == 4096:
            check(src, directory / "out.parquet", ["id"])
        else:
            run("refuse", src, "LimitExceeded", "id")


def large(directory):
    source = directory / "large.parquet"
    output = directory / "large-out.parquet"
    batch = pa.table({"id": pa.array(range(4096)), "payload": pa.repeat(b"j" * 4096, 4096)})
    with pq.ParquetWriter(source, batch.schema, compression="NONE", use_dictionary=False, write_statistics=False) as writer:
        for _ in range(64):
            writer.write_table(batch)
    assert source.stat().st_size >= 1 << 30
    measurement = json.loads(run("project", source, output, "payload", timeout=240))
    before, after = pq.ParquetFile(source), pq.ParquetFile(output)
    assert after.schema_arrow.names == ["payload"] and after.metadata.num_rows == 64 * 4096
    with source.open("rb") as a, output.open("rb") as b:
        for i in range(64):
            assert chunk_digest(a, before.metadata.row_group(i).column(1)) == chunk_digest(b, after.metadata.row_group(i).column(0))
    print(f"Large-file projection (64 retained chunk hashes): {measurement}", flush=True)


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Run this test suite with Python assertions enabled.")
    parser = argparse.ArgumentParser()
    parser.add_argument("suite", choices=["standard", "layouts", "widths", "filters", "limits", "large", "all"])
    options = parser.parse_args()
    if pa.__version__ != "26.0.1":
        raise RuntimeError("Install pyarrow==26.0.1 for interoperability verification.")
    with tempfile.TemporaryDirectory() as work:
        for suite in [standard, layouts, widths, filters, limits, large]:
            if options.suite in ("all", suite.__name__):
                suite(Path(work))
