// 游戏历史（需求九）：localStorage 持久 Top5 —— 键 gameHistory = JSON 数组 { score, time }
//   time = 局终时间 ISO 串（toISOString，UTC）→ C# 侧解析转本地展示；容量上限 50 条防胀；
//   Top5 语义 = 得分降序；平局新者先（time 大者前）
window.gameSaveResult = (score) => {
    try {
        const key = "gameHistory";
        const list = JSON.parse(localStorage.getItem(key) || "[]");
        list.push({ score, time: new Date().toISOString() });
        list.sort((a, b) => b.score - a.score || (a.time < b.time ? 1 : -1));
        if (list.length > 50) list.length = 50;
        localStorage.setItem(key, JSON.stringify(list));
    } catch (e) { /* 存储不可用：静默（结算弹窗不依赖历史） */ }
};

// 读取 Top n（保存时已降序；slice 即前 n 条）
window.gameLoadTop = (n) => {
    try {
        const list = JSON.parse(localStorage.getItem("gameHistory") || "[]");
        return list.slice(0, n);
    } catch (e) { return []; }
};
