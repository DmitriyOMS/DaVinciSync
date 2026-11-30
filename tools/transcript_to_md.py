import json, sys, re
from datetime import datetime

src, out = sys.argv[1], sys.argv[2]
sys.stdout.reconfigure(encoding='utf-8')

def when(ts):
    return datetime.fromisoformat(ts.replace('Z', '+00:00')).astimezone().strftime('%d.%m.%Y %H:%M')

MID = re.compile(r'The user sent a new message while you were working:\s*(.*?)\s*(?:This is how Claude Code surfaces|$)', re.S)

def user_texts(content):
    if isinstance(content, str):
        return [content]
    texts = []
    for b in content:
        if b.get('type') == 'text':
            texts.append(b['text'])
        elif b.get('type') == 'image':
            texts.append('*[изображение — снимок экрана]*')
        elif b.get('type') == 'tool_result':
            c = b.get('content')
            raw = c if isinstance(c, str) else ' '.join(x.get('text', '') for x in (c or []) if isinstance(x, dict))
            m = MID.search(raw or '')
            if m: texts.append('*(во время работы)* ' + m.group(1).strip())
    return texts

def clean(t):
    t = re.sub(r'<system-reminder>.*?</system-reminder>', '', t, flags=re.S)
    t = re.sub(r'\[Image: [^\]]*\]', '', t)
    return t.strip()

lines = [json.loads(l) for l in open(src, encoding='utf-8')]
md = ['# DaVinciSync — переписка, часть 2 (30.11–01.12.2026)', '',
      'Продолжение `Переписка.md`: сборка приложения, этапы 6–7, исправления по ручным проверкам. '
      'Сообщения пользователя и ответы Claude; служебные вызовы инструментов опущены. '
      'Исходная выгрузка сессии — `docs/Сессии/session-2.zip`.', '']
last_role = None
for d in lines:
    att = d.get('attachment') or {}
    if not d.get('isSidechain') and att.get('type') == 'queued_command' and (att.get('origin') or {}).get('kind') == 'human':
        md += [f"## Пользователь · во время работы · {when(att.get('timestamp') or d.get('timestamp'))}", '', att['prompt'].strip(), '']
        continue
    if d.get('isSidechain') or d.get('type') not in ('user', 'assistant'):
        continue
    msg = d.get('message') or {}
    ts = d.get('timestamp')
    if not ts:
        continue
    if d['type'] == 'user':
        texts = [clean(t) for t in user_texts(msg.get('content', ''))]
        texts = [t for t in texts if t and not t.startswith('<') and 'Tool loaded' not in t
                 and not t.startswith('Base directory for this skill')]
        if not texts:
            continue
        md += [f'## Пользователь · {when(ts)}', '', '\n\n'.join(texts), '']
        last_role = 'user'
    else:
        blocks = msg.get('content') or []
        if isinstance(blocks, str):
            blocks = [{'type': 'text', 'text': blocks}]
        for b in blocks:
            if b.get('type') == 'text' and clean(b['text']):
                md += [f'## Claude · {when(ts)}', '', clean(b['text']), '']
            elif b.get('type') == 'tool_use' and b.get('name') == 'AskUserQuestion':
                for q in b['input'].get('questions', []):
                    md += [f'## Claude · вопрос · {when(ts)}', '', f"**{q['question']}**"]
                    md += [f"- {o['label']}" for o in q.get('options', [])] + ['']
            elif b.get('type') == 'tool_use' and b.get('name') == 'mcp__ccd_turn__wrap_up':
                i = b['input']
                if i.get('ask'):
                    md += [f'## Claude · итог и вопрос · {when(ts)}', '', i.get('recap', ''), '',
                           f"**{i['ask']}** — " + ' / '.join(a.get('label', a.get('action', '')) for a in i.get('actions', [])), '']
open(out, 'w', encoding='utf-8').write('\n'.join(md))
print(sum(1 for x in md if x.startswith('## Пользователь')), 'user msgs,', sum(1 for x in md if x.startswith('## Claude')), 'claude blocks')
