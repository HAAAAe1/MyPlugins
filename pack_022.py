import zipfile, json, io, os

root = os.path.join(os.environ['APPDATA'], 'XIVLauncherCN', 'installedPlugins', 'TribalCall', '0.2.2')
out = 'dist/TribalCall-0.2.2.zip'
with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED) as z:
    z.write(os.path.join(root, 'TribalCall.dll'), 'TribalCall.dll')
    z.write(os.path.join(root, 'TribalCall.json'), 'TribalCall.json')
print(out, os.path.getsize(out))

changelog = (
    '0.2.2：到任务点自动索敌。以前只看「有没有进战斗」，而任务点的怪大多站桩不主动咬人，'
    '所以人站在怪面前也一直不动。现在索敌条件改成按阶段：到任务点（AtSpot）、任务做起来'
    '（Questing）或已经进战斗，就主动找最近的活着的战斗 NPC 打；跑图（Walking）不索敌，'
    '路边有怪也不理，坐骑能一路骑过去。事件物件仍然只在真的打起来以后才算敌人，'
    '避免站在任务点上对着任务标记放技能。'
)

p = 'pluginmaster.json'
d = json.load(io.open(p, encoding='utf-8'))
for e in d:
    if e['InternalName'] != 'TribalCall':
        continue
    e['AssemblyVersion'] = '0.2.2.0'
    e['LastUpdate'] = 1796055000
    e['Changelog'] = changelog
    url = 'https://raw.githubusercontent.com/HAAAAe1/MyPlugins/main/dist/TribalCall-0.2.2.zip'
    e['DownloadLinkInstall'] = url
    e['DownloadLinkUpdate'] = url
io.open(p, 'w', encoding='utf-8').write(json.dumps(d, ensure_ascii=False, indent=2) + '\n')
print('master ok')
