"""Compile an overlay gettext .po file to a binary .mo (pure standard library).

Mayan's image ships no msgfmt binary; the overlay entrypoint calls this at container start
so the tracked source of truth stays the readable .po file. Supports the subset this overlay
uses: msgid/msgstr pairs with escaped string literals (no contexts or plurals).
"""
import ast
import struct
import sys


def parse(path):
    entries = []
    msgid = None
    msgstr = None
    for raw in open(path, encoding='utf-8'):
        line = raw.rstrip('\n')
        if line.startswith('msgid '):
            if msgid is not None and msgstr is not None:
                entries.append((msgid, msgstr))
            msgid = ast.literal_eval(line[6:])
            msgstr = None
        elif line.startswith('msgstr '):
            msgstr = ast.literal_eval(line[7:])
        elif line.startswith('"') and msgstr is not None:
            msgstr += ast.literal_eval(line)
        elif line.startswith('"') and msgid is not None:
            msgid += ast.literal_eval(line)
    if msgid is not None and msgstr is not None:
        entries.append((msgid, msgstr))
    return [(k.encode('utf-8'), v.encode('utf-8')) for k, v in entries]


def write_mo(entries, path):
    entries = sorted(dict(entries).items())
    keys = b''
    values = b''
    key_offsets = []
    value_offsets = []
    for key, value in entries:
        key_offsets.append((len(keys), len(key)))
        keys += key + b'\x00'
        value_offsets.append((len(values), len(value)))
        values += value + b'\x00'
    count = len(entries)
    header_size = 7 * 4
    key_table_offset = header_size
    value_table_offset = key_table_offset + count * 8
    key_data_offset = value_table_offset + count * 8
    value_data_offset = key_data_offset + len(keys)
    with open(path, 'wb') as out:
        out.write(struct.pack('<7I', 0x950412DE, 0, count, key_table_offset,
                              value_table_offset, 0, 0))
        for offset, length in key_offsets:
            out.write(struct.pack('<2I', length, key_data_offset + offset))
        for offset, length in value_offsets:
            out.write(struct.pack('<2I', length, value_data_offset + offset))
        out.write(keys)
        out.write(values)


if __name__ == '__main__':
    entries = parse(sys.argv[1])
    write_mo(entries, sys.argv[2])
    print('compiled %d messages to %s' % (len(entries), sys.argv[2]))
