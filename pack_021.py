import zipfile, json, io, os

root = os.path.join(os.environ['APPDATA'], 'XIVLauncherCN', 'installedPlugins', 'TribalCall', '0.2.1')
out = 'dist/TribalCall-0.2.1.zip'
with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED) as z:
    z.write(os.path.join(root, 'TribalCall.dll'), 'TribalCall.dll')
    z.write(os.path.join(root, 'TribalCall.json'), 'TribalCall.json')
print(out, os.path.getsize(out))

changelog = (
    '0.2.1：不再一路乱按。三处收紧：'
    '① 坐在坐骑上一律不碰技能，也不再主动下马（0.2.0 会自动按「下坐骑」，刚上马就被拽下来）；'
    '② 没进战斗时只打你自己点中的怪，不再自动索敌——以前把 EventObj 也当怪，'
    '跑图路上满地的任务标记被当成敌人，技能从头按到尾；'
    '③ 选中任务 NPC 不再算敌人，只有活着的战斗 NPC 和战斗中出现的事件物件才算。'
    '另外硬按前先查冷却，GCD 没好的格子直接跳过，不再「叮叮叮」。'
)

p = 'pluginmaster.json'
d = json.load(io.open(p, encoding='utf-8'))
for e in d:
    if e['InternalName'] != 'TribalCall':
        continue
    e['AssemblyVersion'] = '0.2.1.0'
    e['LastUpdate'] = 1796054400
    e['Changelog'] = changelog
    url = 'https://raw.githubusercontent.com/HAAAAe1/MyPlugins/main/dist/TribalCall-0.2.1.zip'
    e['DownloadLinkInstall'] = url
    e['DownloadLinkUpdate'] = url
io.open(p, 'w', encoding='utf-8').write(json.dumps(d, ensure_ascii=False, indent=2) + '\n')
print('master ok')
