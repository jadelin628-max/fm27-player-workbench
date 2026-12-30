"""CA 成长幅度评估模型（估算模型，非游戏内部模拟器）。

依据（社区公开逆向与实测，主要来自 LightningFlik 对 FM24 代码/测试台研究，caiograco 在 FM27 存档验证档位）：
1. 档位硬上限：1–5 档分别卡在 PA 的 70/75/85/95/100%（向下取整），已达 CA 不回收。
2. 低性格二次上限：职业素养或野心 <=3 时另受约 60–90% PA 限制（任一为 1 时目标封顶约 0.70 PA）；
   职业 <=3 时永远无法通过月突破绕过。
3. 月度突破（不改变档位本身）：
   - 训练设施 >=17 且职业 >=15 且 PA >=180：每月必突破（上限形同虚设）；
   - 设施 <17 且 PA >=125：月突破概率为 0；
   - 其余（设施 >=17 或 PA <125）：月突破概率 = (职业 - 9) / 120（职业 <=9 为 0）。
4. 比赛经验月积分与 CA 增速（LightningFlik 实测表 + 免费档规则）：
   - 成人（21 岁基准）月积分 0/20/60/80/100/125/150 对应约 0/0.28/0.32/0.42/1.62/1.80/1.80 CA/月；
     Band 4（100 分）是解除单项属性月增长限制的关键跃迁点，125 分接近满收益。
   - U18 免费 Band（按职业素养）：Pro15+ → Band4（100 分等效）；Pro6–14 → Band3（80 分）；Pro<=5 的 17 岁及以下 → Band3（80 分），18 岁 → Band2（60 分）。
   - 19–20 岁每月有 det/20 概率继续享受青年待遇（模型按期望值折算）。
   - 年龄速度系数与接近 PA 衰减由 post-2415 五年测试曲线（CA57/PA166 第 12/24/36/48/60 月 ≈ 97.2/118.1/135.6/147.2/161.2）校准。
5. 性格与档位速度乘区（harness 实测）：职业 1–5 ×0.70、14+ ×1.15；野心 1 ×0.65、18+ ×1.48；档位速度差约 ±3%。
"""

CAP = {1: 0.70, 2: 0.75, 3: 0.85, 4: 0.95, 5: 1.00}
ODDS = {
    1: [30, 60, 5, 5, 0], 2: [25, 55, 15, 5, 0], 3: [20, 50, 25, 5, 0], 4: [15, 45, 35, 5, 0], 5: [10, 40, 45, 5, 0],
    6: [9, 35, 50, 5, 1], 7: [8, 30, 55, 5, 2], 8: [7, 25, 60, 5, 3], 9: [6, 20, 65, 5, 4], 10: [5, 10, 70, 10, 5],
    11: [4, 5, 65, 20, 6], 12: [3, 5, 60, 25, 7], 13: [2, 5, 55, 30, 8], 14: [1, 5, 50, 35, 9], 15: [0, 5, 45, 40, 10],
    16: [0, 5, 35, 45, 15], 17: [0, 5, 25, 50, 20], 18: [0, 5, 15, 55, 25], 19: [0, 5, 5, 60, 30], 20: [0, 0, 5, 60, 35],
}
GRADES = {'S': '爆发成长', 'A': '高速成长', 'B': '稳健成长', 'C': '缓慢成长', 'D': '受限微增', 'E': '封顶停滞'}


def _clamp(v, lo, hi):
    return max(lo, min(hi, v))


def _lerp(x, points):
    if x <= points[0][0]:
        return points[0][1]
    for i in range(1, len(points)):
        x1, y1 = points[i]
        if x <= x1:
            x0, y0 = points[i - 1]
            return y1 if x1 == x0 else y0 + (y1 - y0) * (x - x0) / (x1 - x0)
    return points[-1][1]


def roll_score(p, tf=None):
    pro, amb, det = p.get('pro') or 0, p.get('amb') or 0, p.get('det') or 0
    if not (pro > 0 and amb > 0 and det > 0):
        return None
    fac = tf if tf is not None else (p.get('fac') if p.get('fac') is not None else (p.get('tf') or 0))
    score = (pro + amb + det) / 3.0 - 4.0 + (fac / 4.0 if fac else 0.0) + ((p.get('mor') or 10) - 10) / 2.0
    return int(_clamp(int(score), 1, 20))


def breakthrough_prob(pro, pa, fac):
    if pro <= 9:
        return 0.0
    if fac >= 17 and pro >= 15 and pa >= 180:
        return 1.0
    if fac >= 17 or pa < 125:
        return (pro - 9) / 120.0
    return 0.0


def free_band_pts(age, pro):
    if not (0 < age <= 18) or pro <= 0:
        return 0
    if pro >= 15:
        return 100
    if pro >= 6:
        return 80
    return 80 if age <= 17 else 60


# 基准曲线直接取 LightningFlik 实测表（实测球员性格接近普通均值），性格乘区相对普通基线（职业 11 / 野心 10 = 1.0）
ADULT21_PTS_CURVE = [(0, 0.0), (20, 0.28), (40, 0.30), (60, 0.32), (80, 0.42), (99, 0.85), (100, 1.62), (125, 1.80), (150, 1.80), (200, 1.85)]
U18_PTS_CURVE = [(0, 1.26), (60, 1.26), (80, 1.26), (99, 1.30), (100, 1.56), (125, 2.72), (150, 2.76), (200, 2.78)]
AGE_SPEED_FACTOR = [(15, 1.0), (16, 0.92), (17, 1.0), (18, 1.05), (19, 0.65), (20, 0.92), (21, 1.0), (22, 0.88), (23, 0.78), (24, 0.72), (25, 0.58), (26, 0.45), (27, 0.26), (28, 0.09), (30, 0.03), (31, 0.0), (45, 0.0)]
U18_AGE_FACTOR = [(15, 1.0), (16, 0.92), (17, 1.0), (18, 1.05), (19, 1.0)]


def pro_mult(pro):
    if pro <= 0:
        return 1.0
    return _lerp(pro, [(1, 0.70), (5, 0.70), (11, 1.0), (14, 1.15), (20, 1.15)])


def amb_mult(amb):
    if amb <= 0:
        return 1.0
    return _lerp(amb, [(1, 0.65), (10, 1.0), (18, 1.48), (20, 1.48)])


def base_monthly_gain(age, ca, pa, eff_pts, pro, amb, t):
    # 接近 PA 时的渐近减速（对社区 60 个月曲线拟合：h0=60, 指数 0.4）
    headroom = _clamp(((pa - ca) / 60.0) ** 0.4, 0.12, 1.0) if pa > 0 else 1.0
    if age <= 18:
        raw = _lerp(eff_pts, U18_PTS_CURVE) * _lerp(age, U18_AGE_FACTOR)
    else:
        raw = _lerp(eff_pts, ADULT21_PTS_CURVE) * _lerp(age, AGE_SPEED_FACTOR)
    tm = 0.94 + 0.012 * (t if t >= 1 else 3)
    return raw * headroom * pro_mult(pro) * amb_mult(amb) * tm


def growth_estimate(p, xp_pts=None, horizon=24):
    ca = float(p.get('ca') or 0)
    pa = float(p.get('pa') or 0)
    age = p.get('a') or p.get('age') or 0
    t = p.get('t') if isinstance(p.get('t'), (int, float)) else 0
    pro, amb, det = p.get('pro') or 0, p.get('amb') or 0, p.get('det') or 0
    tf = p.get('fac') if p.get('fac') is not None else (p.get('tf') or 0)
    if pa <= 0 or ca <= 0 or age <= 0:
        return None

    if t in CAP:
        hard_cap = int(pa * CAP[t])
        cap_pct = CAP[t]
    else:
        t = 0
        rs = roll_score(p, tf)
        exp_pct = (sum(ODDS[rs][k] / 100.0 * CAP[k + 1] for k in range(5))) if rs else 0.88
        hard_cap = int(pa * exp_pct)
        cap_pct = exp_pct

    char_cap = pa
    char_brake = (0 < pro <= 3) or (0 < amb <= 3)
    if char_brake:
        mmin = min(x for x in (pro, amb) if x > 0) if (pro > 0 and amb > 0) else 2
        char_cap = int(pa * (0.70 if mmin == 1 else 0.80))
    eff_cap = min(hard_cap, char_cap, pa)

    pbr = 0.0 if (0 < pro <= 3) else breakthrough_prob(pro, pa, tf)
    elite_bypass = (tf >= 17 and pro >= 15 and pa >= 180)
    if xp_pts is None:
        xp_pts = 100.0
    xp_pts = float(max(0.0, xp_pts))

    def simulate(months):
        c = ca
        reached_cap_month = None
        for m in range(months):
            ag = age + m / 12.0
            eff_pts = xp_pts
            if ag <= 18:
                eff_pts = max(xp_pts, free_band_pts(int(ag), pro))
            elif ag < 21:
                fb = free_band_pts(18, pro)
                prob_y = (det / 20.0) if det > 0 else 0.5
                eff_pts = xp_pts * (1 - prob_y) + max(xp_pts, fb) * prob_y
            g = base_monthly_gain(ag, c, pa, eff_pts, pro, amb, t)
            # 职业 <=3 的低性格硬顶永不突破；其余硬顶在突破月有机会上移
            pro_cap_locked = (0 < pro <= 3)
            above_cap = c >= eff_cap - 1e-6
            if not above_cap:
                gain = min(g, eff_cap - c)
                # 接近顶时当月突破的期望贡献
                if pbr > 0 and not pro_cap_locked and gain > 0.85 * max(g, 1e-6) and pa > eff_cap:
                    gain += min(g * pbr * 0.82, (pa - eff_cap) * 0.5)
            else:
                if elite_bypass:
                    gain = min(g, max(0.0, pa - c))
                elif pbr > 0 and not pro_cap_locked and pa > c:
                    gain = min(g * pbr * 0.82, pa - c)
                else:
                    gain = 0.0
                if reached_cap_month is None:
                    reached_cap_month = m
            # 高于当前档位上限的历史 CA 不跌；28+ 低量比赛或高龄缺比赛有轻微衰退
            if age >= 28 and xp_pts < 60:
                decline = -0.12 if age >= 31 else -0.05
                gain = min(gain, decline) if (gain <= 0.05 or age >= 31) else gain
            c = min(c + gain, pa)
            if c < ca:
                c = ca  # 模型主口径为 CA 增长上限评估，不预测随机性掉 CA（衰退仅单独提示）
        return c, reached_cap_month

    ca12, _ = simulate(12)
    ca24, m_cap = simulate(24)
    d12 = round(max(0.0, ca12 - ca), 1)
    d24 = round(max(0.0, ca24 - ca), 1)
    room = max(0, eff_cap - ca)
    room_pa = max(0, int(pa) - int(ca))

    # 主评级：24 个月预期 CA 增量 d24
    if d24 >= 30:
        grade = 'S'
    elif d24 >= 20:
        grade = 'A'
    elif d24 >= 12:
        grade = 'B'
    elif d24 >= 5:
        grade = 'C'
    elif d24 >= 1.5:
        grade = 'D'
    else:
        grade = 'E'

    # 主因标签（解释“为什么是这个档位”）
    if char_brake and d24 < 10:
        reason = 'chars'
    elif elite_bypass or (pbr >= 0.5):
        reason = 'bypass'
    elif ca >= eff_cap and pbr < 0.05 and room_pa >= 3:
        reason = 'cap'  # 已经硬顶封死
    elif m_cap is not None and ca24 >= eff_cap - 0.5 and eff_cap < pa - 4 and (t in (1, 2, 3, 4) or char_brake):
        reason = 'will_cap'  # 增长期内会触到档位硬顶
    elif room >= 6 and xp_pts < 80 and age >= 19:
        reason = 'xp'  # 空间很大但比赛积分不足
    elif room_pa < 6:
        reason = 'pa'  # 基本练满 PA
    else:
        reason = 'pace'

    return {
        'grade': grade, 'reason': reason, 'label': GRADES[grade],
        'hardCap': hard_cap, 'capPct': round(cap_pct * 100, 1), 'effCap': eff_cap,
        'charCap': char_cap if char_brake else None, 'room': room, 'roomPA': room_pa,
        'pBr': round(pbr * 100, 2), 'eliteBypass': bool(elite_bypass),
        'xpPts': round(xp_pts, 1), 'ca12': round(ca12, 1), 'd12': d12, 'ca24': round(ca24, 1), 'd24': d24,
    }


if __name__ == '__main__':
    p = {'ca': 57, 'pa': 166, 't': 5, 'a': 17, 'pro': 13, 'amb': 11, 'det': 12, 'mor': 12, 'fac': 18}
    print('anchor (target 12m 97.2 / 24m 118.1):', growth_estimate(p, xp_pts=125)['ca12'], growth_estimate(p, xp_pts=125)['ca24'])
    # 五年曲线手算核对
    for t in (1, 5):
        row = []
        for m in (12, 24, 36, 48, 60):
            # 用不同 horizon 简单模拟
            ca0 = 57.0
            # quick inline simulate via growth_estimate? do 12/24
        r = growth_estimate(p if t == 5 else dict(p, t=1), xp_pts=125)
        print(f'tier {t}: d12={r["d12"]} d24={r["d24"]} effCap={r["effCap"]} grade={r["grade"]} reason={r["reason"]}')
    for t in range(1, 6):
        rr = growth_estimate({'ca': 90, 'pa': 160, 't': t, 'a': 21, 'pro': 13, 'amb': 12, 'det': 12, 'mor': 12, 'fac': 8}, xp_pts=100)
        print(f'21yo t={t}: effCap={rr["effCap"]} d12={rr["d12"]} d24={rr["d24"]} grade={rr["grade"]} reason={rr["reason"]}')
