import zipfile, json, io, os

root = os.path.join(os.environ['APPDATA'], 'XIVLauncherCN', 'installedPlugins', 'TribalCall', '0.2.3')
out = 'dist/TribalCall-0.2.3.zip'
with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED) as z:
    z.write(os.path.join(root, 'TribalCall.dll'), 'TribalCall.dll')
    z.write(os.path.join(root, 'TribalCall.json'), 'TribalCall.json')
print(out, os.path.getsize(out))

changelog = (
    '0.2.3：修「做完战斗部族，下一个部族不切职业」。根因是判断「已经穿着」只看 CurrentGearsetIndex，'
    '而它记的是「上一次用套装切过去的索引」，玩家手动换职业后不更新——做完战斗部族换成别的职业，'
    '索引还停在第 10 套，插件就以为已经穿着，到了采集/生产部族直接跳过切换。'
    '现在索引和套装职业都要对才算穿着；切装失败不再一次就放弃，15 秒内每 3 秒重发（过图时等 45 秒）；'
    '每次切与不切都写日志。新增 /tc job：列出当前索引、当前职业和战斗/采集/生产三套各自对应的职业。'
)

p = 'pluginmaster.json'
d = json.load(io.open(p, encoding='utf-8'))
for e in d:
    if e['InternalName'] != 'TribalCall':
        continue
    e['AssemblyVersion'] = '0.2.3.0'
    e['LastUpdate'] = 1796055600
    e['Changelog'] = changelog
    url = 'https://raw.githubusercontent.com/HAAAAe1/MyPlugins/main/dist/TribalCall-0.2.3.zip'
    e['DownloadLinkInstall'] = url
    e['DownloadLinkUpdate'] = url
io.open(p, 'w', encoding='utf-8').write(json.dumps(d, ensure_ascii=False, indent=2) + '\n')
print('master ok')
