import gzip, struct, os

def read_nbt(data, pos=0):
    def read_tag(t, p):
        if t == 1: v = struct.unpack_from('>b', data, p)[0]; return v, p+1
        if t == 2: v = struct.unpack_from('>h', data, p)[0]; return v, p+2
        if t == 3: v = struct.unpack_from('>i', data, p)[0]; return v, p+4
        if t == 4: v = struct.unpack_from('>q', data, p)[0]; return v, p+8
        if t == 5: v = struct.unpack_from('>f', data, p)[0]; return v, p+4
        if t == 6: v = struct.unpack_from('>d', data, p)[0]; return v, p+8
        if t == 7:
            n = struct.unpack_from('>i', data, p)[0]; p += 4
            return list(data[p:p+n]), p+n
        if t == 8:
            n = struct.unpack_from('>H', data, p)[0]; p += 2
            return data[p:p+n].decode('utf-8','replace'), p+n
        if t == 9:
            it = struct.unpack_from('>b', data, p)[0]; p += 1
            n = struct.unpack_from('>i', data, p)[0]; p += 4
            items = []
            for _ in range(n):
                v, p = read_tag(it, p); items.append(v)
            return items, p
        if t == 10:
            d = {}
            while True:
                tt = struct.unpack_from('>b', data, p)[0]; p += 1
                if tt == 0: break
                n = struct.unpack_from('>H', data, p)[0]; p += 2
                name = data[p:p+n].decode('utf-8','replace'); p += n
                v, p = read_tag(tt, p); d[name] = v
            return d, p
        if t == 11:
            n = struct.unpack_from('>i', data, p)[0]; p += 4
            return list(struct.unpack_from('>%di'%n, data, p)), p+4*n
        if t == 12:
            n = struct.unpack_from('>i', data, p)[0]; p += 4
            return list(struct.unpack_from('>%dq'%n, data, p)), p+8*n
        raise ValueError(f'tag {t}')
    t = struct.unpack_from('>b', data, pos)[0]; pos += 1
    n = struct.unpack_from('>H', data, pos)[0]; pos += 2 + n
    return read_tag(10, pos)[0]

MODE = {0:'生存',1:'创造',2:'冒险',3:'旁观'}
DIFF = {0:'和平',1:'简单',2:'普通',3:'困难'}

saves_dir = r"D:\.minecraft\versions\1.21.11-Fabric 0.19.3\saves"
for name in sorted(os.listdir(saves_dir)):
    p = os.path.join(saves_dir, name, 'level.dat')
    if not os.path.isfile(p): continue
    raw = open(p,'rb').read()
    if raw[:2] == b'\x1f\x8b': raw = gzip.decompress(raw)
    nbt = read_nbt(raw)
    d = nbt.get('Data', nbt)
    print('='*66)
    print(f'存档目录: {name}')
    print(f'  LevelName            = {d.get("LevelName")!r}')
    print(f'  --- 世界默认设置 ---')
    print(f'  Data.GameType        = {d.get("GameType")}  -> {MODE.get(d.get("GameType"),"?")}')
    print(f'  Data.Difficulty      = {d.get("Difficulty")}  -> {DIFF.get(d.get("Difficulty"),"?")}')
    print(f'  Data.allowCommands   = {d.get("allowCommands")}   (1=作弊开)')
    pl = d.get('Player')
    if isinstance(pl, dict):
        pgt = pl.get('playerGameType')
        print(f'  --- 玩家状态（Player 标签）---')
        print(f'  Player.playerGameType= {pgt}  -> {MODE.get(pgt,"?")}')
        print(f'  Player.Difficulty    = {pl.get("Difficulty")}')
        print(f'  Player.SelectedItemSlot = {pl.get("SelectedItemSlot")}')
        print(f'  Player 键数 = {len(pl)}')
    else:
        print(f'  Player 标签: {type(pl).__name__}  (无玩家数据 = 从未进过这个世界)')
    gr = d.get('game_rules')
    if isinstance(gr, dict):
        keep = {k:v for k,v in gr.items() if 'keepInventory' in k or 'doDaylight' in k}
        print(f'  game_rules 抽样 = {keep}')