import zipfile, json, io, os

root = os.path.join(os.environ['APPDATA'], 'XIVLauncherCN', 'installedPlugins', 'TribalCall', '0.2.4')
out = 'dist/TribalCall-0.2.4.zip'
with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED) as z:
    z.write(os.path.join(root, 'TribalCall.dll'), 'TribalCall.dll')
    z.write(os.path.join(root, 'TribalCall.json'), 'TribalCall.json')
print(out, os.path.getsize(out))

changelog = (
    '0.2.4：矮人族的传送点换成奥斯塔尔严命城（#136）。原来传给乔布要塞（#132）——'
    '沃茨之锤在城北、乔布要塞在城市最南端，直线距离近但实际要穿城绕一大圈。'
    '现在部族清单支持钉死传送点（AetheryteOverride），钉了的部族不再按距离自动挑最近的大水晶；'
    '其余部族仍按距离自动选。'
)

p = 'pluginmaster.json'
d = json.load(io.open(p, encoding='utf-8'))
for e in d:
    if e['InternalName'] != 'TribalCall':
        continue
    e['AssemblyVersion'] = '0.2.4.0'
    e['LastUpdate'] = 1796056800
    e['Changelog'] = changelog
    url = 'https://raw.githubusercontent.com/HAAAAe1/MyPlugins/main/dist/TribalCall-0.2.4.zip'
    e['DownloadLinkInstall'] = url
    e['DownloadLinkUpdate'] = url
io.open(p, 'w', encoding='utf-8').write(json.dumps(d, ensure_ascii=False, indent=2) + '\n')
print('master ok')
