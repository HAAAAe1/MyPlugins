import zipfile, json, io, os

root = os.path.join(os.environ['APPDATA'], 'XIVLauncherCN', 'installedPlugins', 'TribalCall', '0.2.7')
out = r'dist/TribalCall-0.2.7.zip'

with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED) as z:
    z.write(os.path.join(root, 'TribalCall.dll'), 'TribalCall.dll')
    z.write(os.path.join(root, 'TribalCall.json'), 'TribalCall.json')

print(out, os.path.getsize(out))

p = 'pluginmaster.json'
d = json.load(io.open(p, encoding='utf-8'))

for e in d:
    if e['InternalName'] != 'TribalCall':
        continue
    e['AssemblyVersion'] = '0.2.7.0'
    e['LastUpdate'] = 1796054700
    e['Changelog'] = (
        "0.2.7：副本里一律不按，没有任何例外。以前是按「插件阶段」放行"
        "（到任务点、任务进行中就可以按），进了副本只要阶段没退出来就照样按键。"
        "现在多一道硬闸：身上只要带着副本绑定（BoundByDuty / 56 / 95，"
        "含排队进场），不管插件在跑什么、怪咬得多狠，一格都不按，"
        "副本、讨伐、大型任务、深层迷宫、特殊场景全部覆盖。"
        "这道闸放在所有阶段判断之前，也放在 Combat 内部再挡一次，"
        "以后改阶段逻辑都不会把它绕过去。UI 上会显示「在副本里，插件不按键」。")
    e['DownloadLinkInstall'] = 'https://raw.githubusercontent.com/HAAAAe1/MyPlugins/main/dist/TribalCall-0.2.7.zip'
    e['DownloadLinkUpdate'] = 'https://raw.githubusercontent.com/HAAAAe1/MyPlugins/main/dist/TribalCall-0.2.7.zip'

io.open(p, 'w', encoding='utf-8').write(json.dumps(d, ensure_ascii=False, indent=2) + "\n")
print('master ok')
