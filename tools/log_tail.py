import sqlite3, os, datetime, sys
sys.stdout.reconfigure(encoding='utf-8')
db = os.path.join(os.environ['LOCALAPPDATA'], 'DaVinciSync', 'state.db')
c = sqlite3.connect(f'file:{db}?mode=ro', uri=True)
for ts, lvl, code, msg in c.execute('SELECT ts, level, code, message FROM log ORDER BY ts DESC LIMIT 25'):
    print(datetime.datetime.fromtimestamp(ts).strftime('%d.%m %H:%M:%S'), lvl, code, msg[:160])
