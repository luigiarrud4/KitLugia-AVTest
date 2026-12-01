"""Varre o GeneralRepairManager.cs, extrai cada RepairAction e agrupa por ALVO real
(chave de registro, serviço, comando, pacote Appx) para achar duplicatas por intenção."""
import io, re, json, collections

src = io.open('KitLugia.Core/GeneralRepairManager.cs', encoding='utf-8').read()

# Cada bloco começa em "repairs.Add(new RepairAction" e termina no "});" de mesmo nível.
blocos = []
for m in re.finditer(r'repairs\.Add\(new RepairAction\s*\{', src):
    i = m.end()
    prof = 1
    while i < len(src) and prof > 0:
        c = src[i]
        if c == '{':
            prof += 1
        elif c == '}':
            prof -= 1
        i += 1
    blocos.append(src[m.start():i])

print('blocos:', len(blocos))

def campo(b, nome):
    m = re.search(nome + r'\s*=\s*"((?:[^"\\]|\\.)*)"', b)
    return m.group(1) if m else ''

itens = []
for b in blocos:
    itens.append({
        'nome': campo(b, 'Name'),
        'cat': campo(b, 'Category'),
        'desc': campo(b, 'Description'),
        'corpo': b,
    })

# --- extração de alvos ---
def alvos(corpo):
    t = set()
    # chaves de registro (HKLM\..., HKCU\..., HKCR\...)
    for k in re.findall(r'HK(?:LM|CU|CR|EY_[A-Z_]+)\\\\?[^"\']*', corpo):
        k = k.replace('\\\\', '\\').strip(' \\').lower()
        t.add('reg:' + k)
    # serviços
    for s in re.findall(r'"net",\s*"(?:stop|start)\s+([A-Za-z0-9_]+)', corpo):
        t.add('svc:' + s.lower())
    for s in re.findall(r'"sc",\s*"(?:stop|start)\s+([A-Za-z0-9_]+)', corpo):
        t.add('svc:' + s.lower())
    for s in re.findall(r'sc config ([A-Za-z0-9_]+)', corpo):
        t.add('svc:' + s.lower())
    # executáveis/comandos relevantes
    for exe in re.findall(r'RunExternalProcess\("([A-Za-z0-9_.\-]+)",\s*"([^"]{0,120})', corpo):
        t.add('cmd:' + exe[0].lower() + ' ' + exe[1].lower()[:60])
    # pacotes Appx
    for pkg in re.findall(r'Get-AppxPackage\s+([A-Za-z0-9_.*,]+)', corpo):
        for p in pkg.lower().split(','):
            t.add('appx:' + p.strip())
    return t

for it in itens:
    it['alvos'] = alvos(it['corpo'])

# --- grupos por alvo compartilhado ---
por_alvo = collections.defaultdict(list)
for it in itens:
    for a in it['alvos']:
        por_alvo[a].append(it['nome'])

print('\n== Alvos compartilhados por 2+ reparos ==')
for a, nomes in sorted(por_alvo.items()):
    if len(set(nomes)) > 1:
        print(f'  {a}')
        for n in dict.fromkeys(nomes):
            print(f'      - {n}')

# --- alvos que indicam ação destrutiva parecida ---
print('\n== Agrupamento por palavra-chave de intenção ==')
chaves = ['cache de icones', 'icone', 'miniatura', 'spooler', 'impress', 'inetpub', 'store',
          'appx', 'xbox', 'defender', 'firewall', 'winsock', 'hosts', 'proxy', 'dns', 'update',
          'sfc', 'dism', 'chkdsk', 'boot', 'bcd', 'taskbar', 'explorer', 'clipboard', 'audio',
          'bluetooth', 'wifi', 'touchpad', 'usb', 'energia', 'power', 'hiberna']
norm = lambda s: s.lower()
for ch in chaves:
    grupo = [it for it in itens if ch in norm(it['nome']) or ch in norm(it['desc'])]
    if len(grupo) > 1:
        print(f'  [{ch}]')
        for it in grupo:
            print(f'      - {it["nome"]}   ({it["cat"]})')

io.open('tests/_repairs_dump.json', 'w', encoding='utf-8').write(
    json.dumps([{k: it[k] for k in ('nome', 'cat', 'desc')} for it in itens], ensure_ascii=False, indent=1))
print('\ndump: tests/_repairs_dump.json')
