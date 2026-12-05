import zipfile, json, io, os

root = os.path.join(os.environ['APPDATA'], 'XIVLauncherCN', 'installedPlugins', 'TribalCall', '0.2.5')
out = 'dist/TribalCall-0.2.5.zip'
with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED) as z:
    z.write(os.path.join(root, 'TribalCall.dll'), 'TribalCall.dll')
    z.write(os.path.join(root, 'TribalCall.json'), 'TribalCall.json')
print(out, os.path.getsize(out))

changelog = (
    '0.2.5：修「打本的时候乱按技能」。0.2.2 把「能不能按」改成了黑名单（只挡传送/换装/准备），'
    '插件闲着（没启动、已跑完、收工后盯 Questionable）时仍然允许出手，你在副本里一进战斗它就开始 1/2/3，'
    '日志里能看到 17:29 对龙巢双足飞龙连发 3617、3638。现在改成白名单：只有「到任务点」(AtSpot) 和'
    '「任务进行中」(Questing) 才碰键盘，跑图路上只在被咬时还手；没跑蛮族、副本、收工盯着的时候一律不按。'
)

p = 'pluginmaster.json'
d = json.load(io.open(p, encoding='utf-8'))
for e in d:
    if e['InternalName'] != 'TribalCall':
        continue
    e['AssemblyVersion'] = '0.2.5.0'
    e['LastUpdate'] = 1796058800
    e['Changelog'] = changelog
    url = 'https://raw.githubusercontent.com/HAAAAe1/MyPlugins/main/dist/TribalCall-0.2.5.zip'
    e['DownloadLinkInstall'] = url
    e['DownloadLinkUpdate'] = url
io.open(p, 'w', encoding='utf-8').write(json.dumps(d, ensure_ascii=False, indent=2) + '\n')
print('master ok')
