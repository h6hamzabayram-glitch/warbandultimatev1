from __future__ import print_function
import io
import json
import os
import sys


def read_lines(path):
    with io.open(path, 'rb') as handle:
        raw = handle.read()
    if raw.startswith(b'\xef\xbb\xbf'):
        raw = raw[3:]
    try:
        text = raw.decode('utf-8')
    except UnicodeDecodeError:
        text = raw.decode('cp1254')
    return text.replace(u'\r\n', u'\n').split(u'\n')


def read_csv(path):
    rows = []
    if os.path.isfile(path):
        for line in read_lines(path):
            if u'|' in line:
                key, value = line.split(u'|', 1)
                rows.append((key, value))
    return rows


def collect_exported(module, translations):
    wanted = {}
    for english, turkish in translations.items():
        wanted[english.replace(u'\n', u'^').replace(u' ', u'_')] = turkish.replace(u'\n', u'^')
    quick = {}
    for line in read_lines(os.path.join(module, 'quick_strings.txt'))[1:]:
        parts = line.split(u' ', 1)
        if len(parts) == 2 and parts[1].strip() in wanted:
            quick[parts[0]] = wanted[parts[1].strip()]
    dialogs = {}
    for line in read_lines(os.path.join(module, 'conversation.txt'))[2:]:
        tokens = line.split()
        if not tokens:
            continue
        for token in tokens[3:]:
            if token in wanted:
                dialogs[tokens[0]] = wanted[token]
                break
    return quick, dialogs


def main():
    module = sys.argv[1]
    native = os.path.join(module, os.pardir, 'Native', 'languages', 'tr')
    target = os.path.join(module, 'languages', 'tr')
    here = os.path.dirname(os.path.abspath(__file__))
    with io.open(os.path.join(here, 'ceviri_tr.json'), 'r', encoding='utf-8') as handle:
        data = json.load(handle)
    if not os.path.isdir(target):
        os.makedirs(target)
    if not os.path.isdir(native):
        print('UYARI: Native Turkce dosyalari bulunamadi, yalnizca mod metinleri yazilacak.')
    overrides = dict(data['named'])
    overrides['quick_strings'], overrides['dialogs'] = collect_exported(module, data['text'])
    names = set(name + '.csv' for name in overrides)
    if os.path.isdir(native):
        names.update(name for name in os.listdir(native) if name.lower().endswith('.csv'))
    for name in sorted(names):
        rows = {}
        order = []
        for source in (os.path.join(target, name), os.path.join(native, name)):
            for key, value in read_csv(source):
                if key not in rows:
                    order.append(key)
                rows[key] = value
        for key, value in sorted(overrides.get(name[:-4], {}).items()):
            if key not in rows:
                order.append(key)
            rows[key] = value.replace(u'\n', u'^')
        with io.open(os.path.join(target, name), 'w', encoding='utf-8', newline=u'\r\n') as handle:
            for key in order:
                handle.write(u'%s|%s\n' % (key, rows[key]))
    missing = []
    for kind, source in (('quick_strings', 'quick_strings.txt'), ('dialogs', 'conversation.txt')):
        known = set(key for key, value in read_csv(os.path.join(target, kind + '.csv')))
        start = 1 if kind == 'quick_strings' else 2
        for line in read_lines(os.path.join(module, source))[start:]:
            tokens = line.split()
            if tokens and tokens[0] not in known:
                missing.append(line.strip())
    with io.open(os.path.join(here, 'eksik.txt'), 'w', encoding='utf-8') as handle:
        handle.write(u'\n'.join(missing))
    print('Cevirisi olmayan satir: %d (ceviri\\eksik.txt)' % len(missing))
    print('Turkce eklendi: %d sabit metin, %d diyalog.' % (len(overrides['quick_strings']), len(overrides['dialogs'])))


if __name__ == '__main__':
    main()
