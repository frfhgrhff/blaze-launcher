import json, os, zipfile

MODS = r"D:\.minecraft\versions\1.21.11-Fabric 0.19.3\mods"
BUILTIN = {"minecraft","java","fabricloader","fabric-loader","fabric","quilt_loader","quilt-loader","quilt","forge","neoforge"}

top_level = {}      # 顶层 mods 目录里的 id
mcdeps = {}         # 顶层 id -> depends（不含内嵌）
jij_ids = {}        # 内嵌 jar 里的 id

for f in sorted(os.listdir(MODS)):
    if not f.endswith(".jar"): continue
    p = os.path.join(MODS, f)
    try:
        with zipfile.ZipFile(p) as z:
            # 顶层元数据
            try:
                with z.open("fabric.mod.json") as fh:
                    m = json.load(fh)
                mid = m.get("id","")
                if mid: top_level[mid] = f
                deps = [k for k in (m.get("depends") or {}) if k not in BUILTIN]
                if deps: mcdeps[f] = deps
            except KeyError:
                pass
            # 内嵌 jar
            for e in z.namelist():
                if e.startswith("META-INF/jars/") and e.endswith(".jar"):
                    try:
                        with z.open(e) as inner:
                            data = inner.read()
                        import io
                        with zipfile.ZipFile(io.BytesIO(data)) as iz:
                            try:
                                with iz.open("fabric.mod.json") as fh:
                                    im = json.load(fh)
                                iid = im.get("id","")
                                if iid: jij_ids[iid] = f
                            except KeyError:
                                pass
                    except Exception:
                        pass
    except Exception as ex:
        print(f"跳过 {f}: {ex}")

print("="*70)
print(f"顶层 mod id 数: {len(top_level)}")
print(f"内嵌 jar 的 mod id 数: {len(jij_ids)}")
print()
print("=== 被依赖但「顶层没有」的 id（启动器会误报为缺失）===")
missing = set()
for f, deps in mcdeps.items():
    for d in deps:
        if d not in top_level:
            where = "内嵌于 " + jij_ids[d] if d in jij_ids else "★ 真的缺失"
            print(f"  {f}")
            print(f"      需要 {d!r}  ->  {where}")
            if d not in jij_ids: missing.add(d)
print()
print(f"真缺失项: {sorted(missing) if missing else '无'}")