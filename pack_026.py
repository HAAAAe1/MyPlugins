import zipfile, json, io, os

root = os.path.join(os.environ['APPDATA'], 'XIVLauncherCN', 'installedPlugins', 'TribalCall', '0.2.6')
out = 'dist/TribalCall-0.2.6.zip'
with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED) as z:
    z.write(os.path.join(root, 'TribalCall.dll'), 'TribalCall.dll')
    z.write(os.path.join(root, 'TribalCall.json'), 'TribalCall.json')
print(out, os.path.getsize(out))

changelog = (
    '0.2.6：修传送点查表。「按距离挑最近大水晶」从来没成功过——row.Level[i].Value 会抛 '
    'InvalidOperationException（RowRef 的 Excel 模块没挂上），整段查表被 catch 吃掉，'
    '每次都退回清单里手写的行号。现在改用 TryGetValue 逐层取坐标，取不到就跳过，'
    '再把搬出来的地名同样改成 TryGetValue；顺带 /tc tp 列出每个部族最终选中的大水晶、距离、'
    '是否被清单钉死，方便核对。矮人族仍钉在奥斯塔尔严命城 #136。'
)

p = 'pluginmaster.json'
d = json.load(io.open(p, encoding='utf-8'))
for e in d:
    if e['InternalName'] != 'TribalCall':
        continue
    e['AssemblyVersion'] = '0.2.6.0'
    e['LastUpdate'] = 1796060300
    e['Changelog'] = changelog
    url = 'https://raw.githubusercontent.com/HAAAAe1/MyPlugins/main/dist/TribalCall-0.2.6.zip'
    e['DownloadLinkInstall'] = url
    e['DownloadLinkUpdate'] = url
io.open(p, 'w', encoding='utf-8').write(json.dumps(d, ensure_ascii=False, indent=2) + '\n')
print('master ok')
