// BetterGI Companion Studio V3.0 — 独立工程化统一任务与中断压栈调度引擎 (EngineVersion = 9)
// 特性：
// 1. 独立源码文件（EmbeddedResource 打包 + 版本/内容哈希双守卫，杜绝旧进程降级回写，支持同版本热修补）
// 2. 全面支持 Pathing / AutoDomain(参数化秘境) / AutoLeyLine(参数化地脉花) / AutoBoss(40体力首领) / AutoStygian(幽境危战) / ClaimDaily(历练点) / SoloTask / CountInventoryItem 统一编排、多级外部中断压栈插队与断点续跑
// 3. 严谨真假完成守卫（绝不因超时失败推进断点，存在失败路线输出 GROUP_INCOMPLETE）；秘境/地脉/首领默认严守绝不消耗脆弱树脂红线并输出 TASK_REWARDS 掉落回执
// 4. V2-Bug-02/13 全任务类型（含单条独立/秘境/背包任务）F10 取消落盘，按稳定 planSignature 跨重部署恢复 interrupted_session.json
// 5. V2-Bug-05/06/14 退门 OCR 优先点击 + 生产入口默认截屏 OCR 防点偏校验、件数基准失败不退化、大门进门失败不空跑且自动重试
// 6. V8 草神（纳西妲）扫码采集背包净增校准：含 nahida_collect 的路线自动开跑前采基准、跑中/收尾输出 BAG_SYNC 真实净增，零虚报零重复累加！
// 7. 向下兼容 BetterGI 0.44~0.67+ 各版本（运行时检测新 API，低版本自动降级不崩溃），同时兼容 Node.js 离线单元测试！

const ENGINE_VERSION = 11;

let _stageAutoSeq = 1;
function ensureStageId(rawId) {
    const clean = String(rawId || "").trim();
    if (clean) return clean;
    return `st_${Date.now().toString(36)}_${(_stageAutoSeq++).toString(36)}`;
}

function isCancelError(err) {
    const msg = String(err || "");
    const lower = msg.toLowerCase();
    return lower.indexOf("operationcanceled") >= 0 ||
           lower.indexOf("taskcanceled") >= 0 ||
           lower.indexOf("cancel") >= 0 ||
           msg.indexOf("取消") >= 0 ||
           lower.indexOf("abort") >= 0;
}

function sanitizeLogToken(s) {
    return String(s || "").replace(/"/g, "'").replace(/[\r\n]+/g, " ; ").trim();
}

function formatLimitLabel(mins) {
    if (!mins || mins <= 0) return "不限时";
    if (mins >= 60) {
        const h = mins / 60;
        return (Number.isInteger(h) ? h : h.toFixed(1)) + "h";
    }
    return mins + "分";
}

function normalizeStage(s, fallbackName) {
    const kind = (s && s.taskKind) ? String(s.taskKind).toLowerCase() : "pathing";
    return {
        stageId: ensureStageId(s && s.stageId),
        operationId: (s && s.operationId) ? String(s.operationId).trim() : "",
        taskKind: kind,
        soloTaskName: (s && s.soloTaskName) ? String(s.soloTaskName) : "",
        inventoryItemNames: Array.isArray(s && s.inventoryItemNames) ? s.inventoryItemNames.map(x => String(x)) : [],
        groupName: (s && s.groupName) ? String(s.groupName) : (fallbackName || "未命名任务"),
        durationMinutes: Number((s && s.durationMinutes) || 0),
        remainingMs: Number((s && s.remainingMs) || 0),
        targetItemName: (s && s.targetItemName) ? String(s.targetItemName) : "",
        targetItemCount: Number((s && s.targetItemCount) || 0),
        goalMode: (s && s.goalMode) ? String(s.goalMode).trim().toLowerCase() : "delta",
        bagSyncItemName: (s && s.bagSyncItemName) ? String(s.bagSyncItemName).trim() : "",
        bagSyncInterval: Math.max(1, Number((s && s.bagSyncInterval) || 5)),
        partyName: (s && s.partyName) ? String(s.partyName) : "",
        requirePartySwitch: Boolean(s && s.requirePartySwitch === true),
        // V9/V11 参数化秘境 / 地脉 / 首领扩展字段（默认严格保护脆弱树脂与指定秘境语义）
        domainName: (s && s.domainName) ? String(s.domainName).trim() : "",
        requireExactDomain: (s && typeof s.requireExactDomain === "boolean") ? s.requireExactDomain : true,
        allowGenericDomainFallback: Boolean(s && s.allowGenericDomainFallback === true),
        roundCount: Math.max(0, Number((s && s.roundCount) || 0)),
        sundaySelectedValue: (s && s.sundaySelectedValue) ? String(s.sundaySelectedValue).trim() : "",
        autoArtifactSalvage: Boolean(s && s.autoArtifactSalvage),
        allowFragileResin: Boolean(s && s.allowFragileResin === true),
        leyLineType: (s && s.leyLineType) ? String(s.leyLineType).trim() : "",
        leyLineCountry: (s && s.leyLineCountry) ? String(s.leyLineCountry).trim() : "蒙德",
        friendshipPartyName: (s && s.friendshipPartyName) ? String(s.friendshipPartyName).trim() : "",
        bossName: (s && s.bossName) ? String(s.bossName).trim() : "",
        routes: Array.isArray(s && s.routes) ? s.routes.slice() : [],
        nextIdx: typeof (s && s.nextIdx) === "number" ? s.nextIdx : -1,
        isInterrupt: Boolean(s && s.isInterrupt)
    };
}

function summarizeSuspended(stack) {
    if (!stack || stack.length === 0) return "";
    const top = stack[stack.length - 1];
    const prog = `${Math.min(top.nextIdx, top.routes.length)}/${top.routes.length}`;
    const remPart = top.remainingMs > 0 ? ` · 剩${Math.max(1, Math.ceil(top.remainingMs / 60000))}分` : "";
    const depthPart = stack.length > 1 ? ` (+${stack.length - 1}层)` : "";
    return `${top.groupName} (${prog}${remPart})${depthPart}`;
}

function formatRewardObject(resObj) {
    if (!resObj || typeof resObj !== "object") return "已完成";
    const parts = [];
    try {
        for (const k of Object.keys(resObj)) {
            const v = resObj[k];
            if (typeof v === "number" && v > 0) parts.push(`${k}×${v}`);
        }
    } catch (_) {}
    return parts.length > 0 ? ("收获: " + parts.slice(0, 8).join("、")) : "已完成";
}

function computeInitialCmdWatermark(prevRuntime, initQueue, nowMs) {
    const prevGen = (prevRuntime && typeof prevRuntime.queueGeneration === "string") ? prevRuntime.queueGeneration : "";
    const curGen = (initQueue && typeof initQueue.queueGeneration === "string") ? initQueue.queueGeneration : "";
    // 若世代发生变化（队列重建），从 0 起算但跳过超过 10 分钟的历史过期命令
    let seq = (prevRuntime && typeof prevRuntime.lastHandledCmdSeq === "number" && prevRuntime.lastHandledCmdSeq > 0 && (!curGen || !prevGen || prevGen === curGen))
        ? prevRuntime.lastHandledCmdSeq
        : 0;
    if (seq === 0 && initQueue && Array.isArray(initQueue.commands)) {
        for (const c of initQueue.commands) {
            if (c && c.seq && (!c.createdAtMs || nowMs - c.createdAtMs > 600000)) {
                if (c.seq > seq) seq = c.seq;
            }
        }
    }
    return seq;
}

function computePlanSignature(stages, ownerAccountKey) {
    if (!Array.isArray(stages) || stages.length === 0) return "";
    const parts = [String(ownerAccountKey || "").trim().toLowerCase()];
    for (const raw of stages) {
        const s = normalizeStage(raw);
        const allRoutes = s.routes.join(",");
        parts.push(
            `${s.taskKind}|${s.groupName}|${s.soloTaskName}|${s.domainName}|${s.sundaySelectedValue}|` +
            `${s.autoArtifactSalvage ? 1 : 0}|${s.allowFragileResin ? 1 : 0}|` +
            `${s.leyLineType}|${s.leyLineCountry}|${s.friendshipPartyName}|${s.bossName}|` +
            `${s.roundCount}|${s.durationMinutes}|${s.targetItemName}|${s.targetItemCount}|${s.partyName}|${s.routes.length}|${allRoutes}`
        );
    }
    const text = parts.join(";");
    // 确定性 FNV-1a 64-bit 风格双哈希（不依赖 Node crypto，BetterGI V8 沙箱与 Node 100% 通用）
    let h1 = 0x811c9dc5;
    let h2 = 0x01000193;
    for (let i = 0; i < text.length; i++) {
        const c = text.charCodeAt(i);
        h1 ^= c;
        h1 = Math.imul(h1, 0x01000193) >>> 0;
        h2 ^= (c + i);
        h2 = Math.imul(h2, 0x85ebca6b) >>> 0;
    }
    return h1.toString(16).padStart(8, "0") + h2.toString(16).padStart(8, "0");
}

function createDefaultWorldVerifier(captureGameRegionFn, recognitionObjectApi) {
    if (typeof captureGameRegionFn !== "function" || !recognitionObjectApi || typeof recognitionObjectApi.Ocr !== "function") {
        return null;
    }
    return async function verifyStillInWorldByOcr() {
        let region = null;
        try {
            region = captureGameRegionFn();
            if (!region || typeof region.findMulti !== "function") return false;

            const collectTexts = (x, y, w, h) => {
                const texts = [];
                try {
                    const resList = region.findMulti(recognitionObjectApi.Ocr(x, y, w, h));
                    const count = resList && typeof resList.count === "number" ? resList.count : 0;
                    for (let i = 0; i < count; i++) {
                        const item = resList[i];
                        if (item && (typeof item.isExist !== "function" || item.isExist()) && item.text) {
                            texts.push(String(item.text));
                        }
                    }
                } catch (_) {}
                return texts.join(" ");
            };

            // 1. 若屏幕中下方出现典型登录大门文案，确认已成功退至登录大门！
            const gateText = collectTexts(560, 760, 800, 260);
            if (/点击进入|开始游戏|切换账号|登出|登录/.test(gateText)) {
                return false;
            }
            // 2. 若右下角仍可见 UID 或底部血条区可见 Lv.，说明仍在游戏大世界中（退门点击偏了或未生效）！
            const uidText = collectTexts(1480, 1015, 440, 65);
            const hpText = collectTexts(680, 980, 320, 75);
            if (/UID\s*[:：]?\s*\d{6,}/i.test(uidText) || /Lv\.?\s*\d+/i.test(hpText)) {
                return true;
            }
            return false;
        } catch (_) {
            return false;
        } finally {
            try { if (region && typeof region.dispose === "function") region.dispose(); } catch (_) {}
        }
    };
}

async function runSchedulerEngine(env) {
    const {
        fileApi, logApi, genshinApi, dispatcherApi, pathingApi,
        sleepFn, clickFn, keyPressFn, setGameMetricsFn, createSoloTask, createRealtimeTimer,
        captureGameRegionFn, recognitionObjectApi,
        createAutoDomainParam, createAutoLeyLineParam, createAutoBossParam, createAutoStygianParam
    } = env;

    function extractPositiveRewardMap(resObj) {
        if (!resObj || typeof resObj !== "object") return null;
        const map = {};
        let count = 0;
        try {
            for (const k of Object.keys(resObj)) {
                const v = Number(resObj[k]);
                if (k && Number.isFinite(v) && v > 0) {
                    map[String(k).trim()] = Math.round(v);
                    count++;
                }
            }
        } catch (_) {}
        return count > 0 ? map : null;
    }

    function emitRewardsMarker(kind, groupName, resObj) {
        const map = extractPositiveRewardMap(resObj);
        if (!map) return;
        try {
            const payload = JSON.stringify(map);
            logApi.info(`[HUD_SCHEDULER] TASK_REWARDS KIND="${sanitizeLogToken(kind)}" GROUP="${sanitizeLogToken(groupName)}" DATA=${payload}`);
        } catch (_) {}
    }
    const verifyStillInWorldFn = typeof env.verifyStillInWorldFn === "function"
        ? env.verifyStillInWorldFn
        : createDefaultWorldVerifier(captureGameRegionFn, recognitionObjectApi);

    function readJsonSafe(path, fallback) {
        try {
            const raw = fileApi.readTextSync(path);
            if (!raw || !raw.trim()) return fallback;
            return JSON.parse(raw.replace(/^\ufeff/, ""));
        } catch (_) {
            return fallback;
        }
    }

    function writeJsonSafe(path, obj) {
        try {
            fileApi.writeTextSync(path, JSON.stringify(obj, null, 2));
        } catch (e) {
            logApi.warn("[定时排班] 保存状态文件失败: {0}", String(e));
        }
    }

    function applyActiveTriggers(triggerNames) {
        const applied = [];
        try { dispatcherApi.clearAllTriggers(); } catch (e) { logApi.warn("[定时排班] 清空实时触发器异常: {0}", String(e)); }
        const list = Array.isArray(triggerNames) ? triggerNames : ["AutoPick"];
        for (const rawName of list) {
            const name = String(rawName || "").trim();
            if (!name) continue;
            try {
                dispatcherApi.addTrigger(createRealtimeTimer(name));
                applied.push(name);
            } catch (e) {
                logApi.warn("[定时排班] 启用实时触发器 {0} 失败: {1}", name, String(e));
            }
        }
        return applied;
    }

    function sanitizePartyName(raw) {
        const s = String(raw || "").trim();
        return s.replace(/^[\s\u3000,，、。.:：;；!！?？"'“”‘’【】\[\]「」《》()（）\-—·]+|[\s\u3000,，、。.:：;；!！?？"'“”‘’【】\[\]「」《》()（）\-—·]+$/g, "");
    }

    function escapeRegexChars(str) {
        return String(str || "").replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
    }

    function buildFuzzyPartyPattern(cleanName) {
        // 当精确名称因 OCR 漏识别末尾“队”字或尾巴误读符号（如“妮露绽放队口”）未命中时，构造高精准度容错正则
        const trimmed = cleanName.replace(/(?:队伍|队)$/, "");
        const core = trimmed.length >= 2 ? trimmed : cleanName;
        if (core.length < 2) return null;
        return `.*${escapeRegexChars(core)}.*`;
    }

    async function switchPartySafe(partyName, preferStatueFirst) {
        const target = sanitizePartyName(partyName);
        if (!target) return false;
        logApi.info("[定时排班] 尝试切换队伍: {0}", target);
        let switchedOk = false;
        const fuzzy = buildFuzzyPartyPattern(target);
        try {
            if (preferStatueFirst) {
                // 实机 Bug #3 修复：运行中热换队往往处于野外战斗/受击/地形中，先传七天神像安全点脱战回血再换队，彻底避免原地卡死 20 秒失败！
                logApi.info("[定时排班] 运行中热换队，先前往七天神像安全点脱战再切换队伍...");
                await genshinApi.tpToStatueOfTheSeven();
                await genshinApi.returnMainUi();
                if (await genshinApi.switchParty(target)) {
                    switchedOk = true;
                } else if (fuzzy && fuzzy !== target && await genshinApi.switchParty(fuzzy)) {
                    logApi.info("[定时排班] 七天神像安全点通过 OCR 容错正则成功切换队伍: {0} ({1})", target, fuzzy);
                    switchedOk = true;
                }
                await genshinApi.returnMainUi();
            } else {
                if (await genshinApi.switchParty(target)) {
                    switchedOk = true;
                } else if (fuzzy && fuzzy !== target && await genshinApi.switchParty(fuzzy)) {
                    logApi.info("[定时排班] 通过 OCR 容错正则成功切换队伍: {0} ({1})", target, fuzzy);
                    switchedOk = true;
                } else {
                    logApi.info("[定时排班] 直接换队失败，前往七天神像安全点重试...");
                    await genshinApi.tpToStatueOfTheSeven();
                    await genshinApi.returnMainUi();
                    if (await genshinApi.switchParty(target)) {
                        switchedOk = true;
                    } else if (fuzzy && fuzzy !== target && await genshinApi.switchParty(fuzzy)) {
                        logApi.info("[定时排班] 七天神像处通过 OCR 容错正则成功切换队伍: {0} ({1})", target, fuzzy);
                        switchedOk = true;
                    }
                    await genshinApi.returnMainUi();
                }
            }
            if (switchedOk) {
                await sleepFn(350);
            }
        } catch (e) {
            if (isCancelError(e)) throw e;
            logApi.warn("[定时排班] 切换队伍异常（可能处于联机或不可换队状态），保持当前队伍: {0}", String(e));
            try { await genshinApi.returnMainUi(); } catch (_) {}
        }
        logApi.info(`[HUD_SCHEDULER] PARTY_SWITCHED NAME="${sanitizeLogToken(target)}" OK=${switchedOk ? 1 : 0}`);
        return switchedOk;
    }

    function tryFindOcrCenter(keywords, x, y, w, h) {
        if (typeof captureGameRegionFn !== "function" || !recognitionObjectApi || typeof recognitionObjectApi.Ocr !== "function") {
            return null;
        }
        let region = null;
        try {
            region = captureGameRegionFn();
            if (!region || typeof region.findMulti !== "function") return null;
            const resList = region.findMulti(recognitionObjectApi.Ocr(x, y, w, h));
            const count = resList && typeof resList.count === "number" ? resList.count : 0;
            for (let i = 0; i < count; i++) {
                const r = resList[i];
                if (!r || (typeof r.isExist === "function" && !r.isExist()) || !r.text) continue;
                const txt = String(r.text);
                if (keywords.some(k => txt.indexOf(k) >= 0)) {
                    const cx = Math.round((Number(r.x) || 0) + (Number(r.width) || 0) / 2);
                    const cy = Math.round((Number(r.y) || 0) + (Number(r.height) || 0) / 2);
                    if (cx > 0 && cy > 0) return { x: cx, y: cy, text: txt };
                }
            }
        } catch (_) {
        } finally {
            try { if (region && typeof region.dispose === "function") region.dispose(); } catch (_) {}
        }
        return null;
    }

    async function logoutToGateSafe() {
        logApi.info("[定时排班] 正在执行退回登录大门（让位待命）...");
        try {
            // V2-Bug-05 修复：先确认已成功回到大世界主界面，若回主界面都失败则严禁盲点坐标并谎报 GATE_STANDBY！
            try {
                await genshinApi.returnMainUi();
            } catch (e) {
                if (isCancelError(e)) throw e;
                logApi.warn("[定时排班] 退门前未能返回大世界主界面，中止盲点坐标: {0}", String(e));
                return false;
            }
            await sleepFn(600);
            keyPressFn("VK_ESCAPE");
            await sleepFn(1500);
            // 派蒙菜单左下退出按钮（基于 1920x1080 基准缩放）
            clickFn(45, 1025);
            await sleepFn(1300);
            // 优先 OCR 定位「退出登录」按钮中心，未命中再回退标准缩放坐标
            const logoutBtn = tryFindOcrCenter(["退出登录", "登出"], 640, 320, 640, 440);
            if (logoutBtn) clickFn(logoutBtn.x, logoutBtn.y);
            else clickFn(960, 485);
            await sleepFn(600);
            // 优先 OCR 定位「确认」按钮中心，未命中再回退标准缩放坐标
            const confirmBtn = tryFindOcrCenter(["确认", "确定"], 760, 620, 620, 260);
            if (confirmBtn) clickFn(confirmBtn.x, confirmBtn.y);
            else clickFn(1160, 755);
            await sleepFn(6500);
            if (typeof verifyStillInWorldFn === "function") {
                const stillInWorld = await verifyStillInWorldFn();
                if (stillInWorld) {
                    logApi.warn("[定时排班] 退门点击后检测到人物仍在大世界（可能分辨率偏移导致点偏），拒绝进入大门待命！");
                    return false;
                }
            }
            logApi.info("[HUD_SCHEDULER] GATE_STANDBY");
            return true;
        } catch (e) {
            if (isCancelError(e)) throw e;
            logApi.warn("[定时排班] 退回登录大门操作异常: {0}", String(e));
            return false;
        }
    }

    async function enterFromGateSafe() {
        logApi.info("[定时排班] 正在从登录大门自动进入大世界...");
        try {
            try {
                await genshinApi.returnMainUi();
                logApi.info("[HUD_SCHEDULER] GATE_ENTERED");
                return true;
            } catch (e) {
                if (isCancelError(e)) throw e;
            }
            for (let attempt = 0; attempt < 10; attempt++) {
                clickFn(960, 950);
                await sleepFn(800);
                clickFn(960, 540);
                await sleepFn(2200);
                try {
                    await genshinApi.returnMainUi();
                    logApi.info("[HUD_SCHEDULER] GATE_ENTERED");
                    return true;
                } catch (e) {
                    if (isCancelError(e)) throw e;
                }
            }
        } catch (e) {
            if (isCancelError(e)) throw e;
            logApi.warn("[定时排班] 自动开门进入异常: {0}", String(e));
        }
        return false;
    }

    const engineRunId = `run_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 8)}`;
    const recentCommandAcks = [];
    const recentGoalResults = [];
    let activeQueueGeneration = "";
    let ownerAccountKey = "";

    function recordCommandAck(seq, type, status, reason, extra) {
        recentCommandAcks.push({
            queueGeneration: activeQueueGeneration,
            operationId: extra && extra.operationId ? String(extra.operationId) : "",
            stageId: extra && extra.stageId ? String(extra.stageId) : "",
            seq: Number(seq) || 0,
            type: String(type || ""),
            status: String(status || "applied"),
            reason: String(reason || ""),
            observedValue: extra && extra.observedValue ? String(extra.observedValue) : ""
        });
        while (recentCommandAcks.length > 30) recentCommandAcks.shift();
    }

    function recordGoalResult(r) {
        const entry = {
            operationId: String(r.operationId || ""),
            stageId: String(r.stageId || ""),
            groupName: String(r.groupName || ""),
            itemName: String(r.itemName || ""),
            goalMode: String(r.goalMode || "delta"),
            status: String(r.status || "unverified"),
            baselineCount: typeof r.baselineCount === "number" ? r.baselineCount : null,
            finalCount: typeof r.finalCount === "number" ? r.finalCount : null,
            gainedCount: typeof r.gainedCount === "number" ? r.gainedCount : null,
            goalCount: Number(r.goalCount || 0),
            completedRuns: Number(r.completedRuns || 0),
            plannedRuns: Number(r.plannedRuns || 0),
            reason: String(r.reason || ""),
            updatedAtUtcMs: Date.now()
        };
        recentGoalResults.push(entry);
        while (recentGoalResults.length > 30) recentGoalResults.shift();
        const bStr = entry.baselineCount === null ? -1 : entry.baselineCount;
        const fStr = entry.finalCount === null ? -1 : entry.finalCount;
        const gStr = entry.gainedCount === null ? -1 : entry.gainedCount;
        logApi.info(
            `[HUD_SCHEDULER] GOAL_RESULT OP="${sanitizeLogToken(entry.operationId)}" STAGE="${sanitizeLogToken(entry.stageId)}" GROUP="${sanitizeLogToken(entry.groupName)}" ITEM="${sanitizeLogToken(entry.itemName)}" MODE="${sanitizeLogToken(entry.goalMode)}" STATUS="${sanitizeLogToken(entry.status)}" BASE=${bStr} FINAL=${fStr} GAINED=${gStr} GOAL=${entry.goalCount} REASON="${sanitizeLogToken(entry.reason)}"`
        );
    }

    function writeRuntimeMirror(mode, active, activeDone, stack, queue, standbyOnComplete, lastCmdSeq, activeTriggers) {
        const now = new Date();
        const pad = (n) => String(n).padStart(2, "0");
        const ts = `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())} ${pad(now.getHours())}:${pad(now.getMinutes())}:${pad(now.getSeconds())}`;
        const stackDetails = (stack || []).slice().reverse().map((s) => {
            const prog = `${Math.min(s.nextIdx, s.routes.length)}/${s.routes.length}`;
            const rem = s.remainingMs > 0 ? ` · 剩${Math.max(1, Math.ceil(s.remainingMs / 60000))}分` : "";
            return `${s.groupName} (${prog}${rem})`;
        });
        const queueDetails = (queue || []).map((q) => {
            if (q.taskKind === "solo") return `[独立]${q.groupName}`;
            if (q.taskKind === "inventory") return `[查背包]${q.groupName}`;
            const lim = q.durationMinutes > 0 ? `(${formatLimitLabel(q.durationMinutes)})` : (q.targetItemCount > 0 ? `(${q.targetItemCount}个)` : "");
            return q.groupName + lim;
        });
        const queueStageIds = (queue || []).map((q) => q.stageId || "");
        writeJsonSafe("runtime_state.json", {
            updatedAt: ts,
            updatedAtUtcMs: Date.now(),
            engineRunId: engineRunId,
            queueGeneration: activeQueueGeneration,
            ownerAccountKey: ownerAccountKey,
            engineVersion: ENGINE_VERSION,
            mode: mode,
            activeGroup: active ? active.groupName : "",
            activeStageId: active ? (active.stageId || "") : "",
            activeTaskKind: active ? active.taskKind : "pathing",
            activeIsInterrupt: active ? Boolean(active.isInterrupt) : false,
            activeDone: activeDone || 0,
            activeTotal: active ? Math.max(1, active.routes.length) : 0,
            activeLimitMin: active ? active.durationMinutes : 0,
            activeTargetItem: active ? active.targetItemName : "",
            activeTargetCount: active ? active.targetItemCount : 0,
            interruptDepth: stack.length,
            suspendedSummary: summarizeSuspended(stack),
            suspendedStack: stackDetails,
            queuedGroups: queueDetails,
            queuedStageIds: queueStageIds,
            activeTriggers: Array.isArray(activeTriggers) ? activeTriggers : [],
            standbyOnComplete: Boolean(standbyOnComplete),
            lastHandledCmdSeq: lastCmdSeq || 0,
            recentCommandAcks: recentCommandAcks.slice(),
            recentGoalResults: recentGoalResults.slice()
        });
    }

    setGameMetricsFn(1920, 1080, 1);

    const initialPlan = readJsonSafe("schedule.json", null);
    const hasStartupAction = Boolean(initialPlan && initialPlan.startupAction && initialPlan.startupAction.type);
    const hasInitialStages = Boolean(initialPlan && Array.isArray(initialPlan.stages) && initialPlan.stages.length > 0);
    if (!hasInitialStages && !hasStartupAction) {
        logApi.warn("[定时排班] 尚未配置任何排班时段，请在主控台或 QQ 机器人下发任务。");
        return;
    }

    ownerAccountKey = (initialPlan && initialPlan.ownerAccountKey) ? String(initialPlan.ownerAccountKey).trim() : "";
    let activeTriggers = applyActiveTriggers(readJsonSafe("triggers_pref.json", ["AutoPick"]));
    let resumeEnabled = initialPlan.resumeFromBreakpoint !== false;
    let standbyOnComplete = initialPlan.standbyOnComplete === true;
    let progressMap = readJsonSafe("progress.json", {});

    const prevRuntime = readJsonSafe("runtime_state.json", null);
    const initQueue = readJsonSafe("command_queue.json", null);
    activeQueueGeneration = (initQueue && typeof initQueue.queueGeneration === "string") ? initQueue.queueGeneration : "";
    let lastCmdSeq = computeInitialCmdWatermark(prevRuntime, initQueue, Date.now());

    const scheduleUpdatedAt = (initialPlan && initialPlan.updatedAt) ? String(initialPlan.updatedAt) : "";
    const schedulePlanSignature = (initialPlan && initialPlan.planSignature)
        ? String(initialPlan.planSignature)
        : computePlanSignature(hasInitialStages ? initialPlan.stages : [], ownerAccountKey);
    const pendingQueue = hasInitialStages
        ? initialPlan.stages.map((s, idx) => normalizeStage(s, "阶段" + (idx + 1)))
        : [];
    const interruptStack = [];
    let completedStageCount = 0;
    let nextImmediateTask = null;
    let lastStandbyReason = "IDLE";

    // V2-Bug-02 & V2-Bug-13 修复：任意任务类型（pathing / solo / inventory，含单条任务）F10 取消均落盘；按确定性 planSignature 跨重部署恢复！
    function persistInterruptedSession(activeTask, currentIdx, remainingMs) {
        const hasContext = Boolean(activeTask) || interruptStack.length > 0 || pendingQueue.length > 0;
        if (!hasContext) return;
        let savedActive = null;
        if (activeTask) {
            savedActive = activeTask.taskKind === "pathing"
                ? { ...activeTask, nextIdx: Math.max(0, currentIdx || 0), remainingMs: Math.max(0, remainingMs || 0) }
                : { ...activeTask, nextIdx: 0, remainingMs: 0 };
        }
        const payload = {
            savedAt: new Date().toISOString(),
            savedAtMs: Date.now(),
            scheduleUpdatedAt: scheduleUpdatedAt,
            planSignature: schedulePlanSignature,
            cancelledGroup: activeTask ? activeTask.groupName : "",
            cancelledTask: savedActive,
            interruptStack: interruptStack.map(s => ({ ...s })),
            pendingQueue: pendingQueue.map(q => ({ ...q }))
        };
        writeJsonSafe("interrupted_session.json", payload);
    }

    // 启动时检测并恢复未过期的同计划 F10 中断现场：优先按 planSignature 匹配（即使重新下发同计划刷新了 updatedAt 也能恢复），换了新排班内容则自动清空绝不诈尸！
    const prevInterrupted = readJsonSafe("interrupted_session.json", null);
    if (prevInterrupted && (Array.isArray(prevInterrupted.interruptStack) || Array.isArray(prevInterrupted.pendingQueue) || prevInterrupted.cancelledTask)) {
        const ageMs = prevInterrupted.savedAtMs ? (Date.now() - Number(prevInterrupted.savedAtMs)) : 0;
        const hasPrevSig = Boolean(prevInterrupted.planSignature);
        const hasCurSig = Boolean(schedulePlanSignature);
        const samePlan = (hasPrevSig && hasCurSig)
            ? (prevInterrupted.planSignature === schedulePlanSignature)
            : (!scheduleUpdatedAt || !prevInterrupted.scheduleUpdatedAt || prevInterrupted.scheduleUpdatedAt === scheduleUpdatedAt);
        const hasRestorable = (Array.isArray(prevInterrupted.interruptStack) && prevInterrupted.interruptStack.length > 0) ||
                              (Array.isArray(prevInterrupted.pendingQueue) && prevInterrupted.pendingQueue.length > 0) ||
                              Boolean(prevInterrupted.cancelledTask);
        if (!hasStartupAction && samePlan && ageMs >= 0 && ageMs <= 12 * 3600 * 1000 && hasRestorable) {
            interruptStack.length = 0;
            pendingQueue.length = 0;
            if (Array.isArray(prevInterrupted.interruptStack)) {
                for (const s of prevInterrupted.interruptStack) interruptStack.push(normalizeStage(s));
            }
            if (Array.isArray(prevInterrupted.pendingQueue)) {
                for (const q of prevInterrupted.pendingQueue) pendingQueue.push(normalizeStage(q));
            }
            if (prevInterrupted.cancelledTask) {
                const ct = normalizeStage(prevInterrupted.cancelledTask);
                if (ct.taskKind !== "pathing" || (ct.routes && ct.routes.length > 0)) {
                    nextImmediateTask = ct;
                }
            }
            writeJsonSafe("interrupted_session.json", {});
            logApi.info(`[HUD_SCHEDULER] INTERRUPTED_SESSION_RESTORED STACK=${interruptStack.length} QUEUE=${pendingQueue.length}`);
        } else if (hasRestorable) {
            writeJsonSafe("interrupted_session.json", {});
        }
    }

    function pullNewCommands() {
        const q = readJsonSafe("command_queue.json", null);
        if (!q || !Array.isArray(q.commands)) return [];
        const fileGen = (typeof q.queueGeneration === "string") ? q.queueGeneration : "";
        if (fileGen && activeQueueGeneration && fileGen !== activeQueueGeneration) {
            activeQueueGeneration = fileGen;
            lastCmdSeq = 0;
        } else if (fileGen && !activeQueueGeneration) {
            activeQueueGeneration = fileGen;
        }
        const fresh = [];
        for (const c of q.commands) {
            if (c && typeof c.seq === "number" && c.seq > lastCmdSeq) fresh.push(c);
        }
        fresh.sort((a, b) => a.seq - b.seq);
        // 实机 Bug #3c 修复：同一批次积压了多条 SWITCH_PARTY 时（例如用户先打错队名又立刻纠正），自动合并只执行最新一条，旧的标 superseded！
        let lastSwitchIdx = -1;
        for (let i = 0; i < fresh.length; i++) {
            if (String(fresh[i].type || "").toUpperCase() === "SWITCH_PARTY") lastSwitchIdx = i;
        }
        if (lastSwitchIdx > 0) {
            const compacted = [];
            for (let i = 0; i < fresh.length; i++) {
                const c = fresh[i];
                if (i < lastSwitchIdx && String(c.type || "").toUpperCase() === "SWITCH_PARTY") {
                    lastCmdSeq = Math.max(lastCmdSeq, Number(c.seq) || 0);
                    recordCommandAck(c.seq, "SWITCH_PARTY", "superseded", "replaced_by_newer_switch_party", { operationId: c.operationId || "" });
                } else {
                    compacted.push(c);
                }
            }
            return compacted;
        }
        return fresh;
    }

    function applyRemoveQueueItem(cmd) {
        const targetId = (cmd && cmd.stageId) ? String(cmd.stageId).trim() : "";
        if (targetId) {
            const foundIdx = pendingQueue.findIndex(q => q && q.stageId === targetId);
            if (foundIdx >= 0) {
                pendingQueue.splice(foundIdx, 1);
                return { status: "applied", reason: `removed_by_id:${targetId}` };
            }
            // A07 修复：已指定 stageId 但在队列中找不到时绝不退回旧索引误删下一个任务！
            return { status: "noop", reason: `stage_not_found:${targetId}` };
        }
        const rmIdx = Number(cmd && cmd.index);
        if (Number.isInteger(rmIdx) && rmIdx >= 0 && rmIdx < pendingQueue.length) {
            pendingQueue.splice(rmIdx, 1);
            return { status: "applied", reason: `removed_by_index:${rmIdx}` };
        }
        return { status: "noop", reason: "index_out_of_range" };
    }

    function extractInterruptStages(cmd) {
        if (Array.isArray(cmd.stages) && cmd.stages.length > 0) {
            return cmd.stages.map((s, i) => normalizeStage(s, `插队阶段${i + 1}`));
        }
        if (cmd.stage) {
            return [normalizeStage(cmd.stage, "插队任务")];
        }
        return [];
    }

    // A03 + A07 + A11 统一三态命令处理器（running / standby / gate_standby 共用，杜绝大门待命吞掉清队/删队，且对不支持动作发明确 rejected 回执！）
    async function handleSharedCommand(mode, cmd, activeCtx) {
        lastCmdSeq = cmd.seq;
        const t = String(cmd.type || "").toUpperCase();
        const cmdMeta = { operationId: cmd.operationId || "", stageId: cmd.stageId || "" };
        const res = { breakLoop: false, wakeUp: false, wantEnterGate: false, cancelled: false, wasInterruptedOut: false };

        if (t === "INTERRUPT") {
            const stages = extractInterruptStages(cmd);
            if (stages.length === 0) {
                recordCommandAck(cmd.seq, t, "rejected", "empty_interrupt_stages", cmdMeta);
                return res;
            }
            if (mode === "running" && activeCtx && activeCtx.task) {
                const frozen = {
                    ...activeCtx.task,
                    remainingMs: activeCtx.deadlineMs > 0 ? Math.max(60000, activeCtx.deadlineMs - Date.now()) : 0,
                    nextIdx: activeCtx.routeIdx
                };
                interruptStack.push(frozen);
                res.wasInterruptedOut = true;
                logApi.info(`[HUD_SCHEDULER] INTERRUPT_PUSH NEW="${sanitizeLogToken(stages.map(s => s.groupName).join("→"))}" SUSPENDED="${sanitizeLogToken(frozen.groupName)}" DEPTH=${interruptStack.length}`);
            }
            // A03 修复：多阶段插队按倒序将第 2..N 段压入 interruptStack，第 1 段设为 nextImmediateTask，确保全部阶段按原顺序完整执行后才恢复底层被冻结任务！
            for (let i = stages.length - 1; i >= 1; i--) {
                stages[i].isInterrupt = (mode === "running");
                interruptStack.push(stages[i]);
            }
            stages[0].isInterrupt = (mode === "running");
            nextImmediateTask = stages[0];
            res.breakLoop = (mode === "running");
            res.wakeUp = true;
            res.wantEnterGate = (mode === "gate_standby");
            recordCommandAck(cmd.seq, t, "applied", `stages=${stages.length}`, { operationId: cmd.operationId || stages[0].operationId || "", stageId: stages[0].stageId || "" });
            return res;
        }

        if (t === "ENQUEUE") {
            if (!Array.isArray(cmd.stages) || cmd.stages.length === 0) {
                recordCommandAck(cmd.seq, t, "rejected", "empty_enqueue_stages", cmdMeta);
                return res;
            }
            const normalized = cmd.stages.map(raw => normalizeStage(raw));
            for (const st of normalized) pendingQueue.push(st);
            if (pendingQueue.length > 0) {
                res.wakeUp = true;
                res.wantEnterGate = (mode === "gate_standby");
            }
            recordCommandAck(cmd.seq, t, "applied", `added=${normalized.length}`, { operationId: cmd.operationId || normalized[0].operationId || "", stageId: normalized[0].stageId || "" });
            return res;
        }

        if (t === "REPLACE_ALL") {
            if (!Array.isArray(cmd.stages)) {
                recordCommandAck(cmd.seq, t, "rejected", "missing_stages", cmdMeta);
                return res;
            }
            if (typeof cmd.standbyOnComplete === "boolean") standbyOnComplete = cmd.standbyOnComplete;
            if (typeof cmd.resumeFromBreakpoint === "boolean") resumeEnabled = cmd.resumeFromBreakpoint;
            interruptStack.length = 0;
            pendingQueue.length = 0;
            const normalized = cmd.stages.map(raw => normalizeStage(raw));
            for (const st of normalized) pendingQueue.push(st);
            res.breakLoop = (mode === "running");
            res.wakeUp = pendingQueue.length > 0;
            res.wantEnterGate = (mode === "gate_standby");
            recordCommandAck(cmd.seq, t, "applied", `replaced=${pendingQueue.length}`, { operationId: cmd.operationId || (normalized[0]?.operationId || ""), stageId: normalized[0]?.stageId || "" });
            return res;
        }

        if (t === "REMOVE_QUEUE_AT") {
            const rm = applyRemoveQueueItem(cmd);
            recordCommandAck(cmd.seq, t, rm.status, rm.reason, cmdMeta);
            return res;
        }

        if (t === "CLEAR_QUEUE") {
            const prevLen = pendingQueue.length;
            pendingQueue.length = 0;
            recordCommandAck(cmd.seq, t, "applied", `cleared=${prevLen}`, cmdMeta);
            return res;
        }

        if (t === "SET_TRIGGERS" && Array.isArray(cmd.triggers)) {
            activeTriggers = applyActiveTriggers(cmd.triggers);
            logApi.info(`[HUD_SCHEDULER] TRIGGERS_UPDATED ACTIVE="${sanitizeLogToken(activeTriggers.join(","))}"`);
            recordCommandAck(cmd.seq, t, "applied", `triggers=${activeTriggers.length}`);
            return res;
        }

        if (t === "RELOAD_PROGRESS") {
            progressMap = readJsonSafe("progress.json", {});
            recordCommandAck(cmd.seq, t, "applied", "reloaded");
            return res;
        }

        if (t === "SET_STANDBY") {
            standbyOnComplete = Boolean(cmd.standbyOnComplete);
            recordCommandAck(cmd.seq, t, "applied", `standby=${standbyOnComplete}`);
            return res;
        }

        if (t === "EXIT_STANDBY") {
            standbyOnComplete = false;
            recordCommandAck(cmd.seq, t, "applied", "exit_standby");
            return res;
        }

        if (t === "ENTER_FROM_GATE") {
            if (mode === "gate_standby") {
                res.wantEnterGate = true;
                res.wakeUp = true;
                recordCommandAck(cmd.seq, t, "applied", "entering_gate");
            } else if (mode === "standby") {
                await enterFromGateSafe();
                if (interruptStack.length > 0 || pendingQueue.length > 0) res.wakeUp = true;
                recordCommandAck(cmd.seq, t, "applied", "entered_from_standby");
            } else {
                recordCommandAck(cmd.seq, t, "noop", "already_running");
            }
            return res;
        }

        if (t === "SWITCH_PARTY" && cmd.partyName) {
            if (mode === "gate_standby") {
                recordCommandAck(cmd.seq, t, "rejected", "unsupported_in_gate_standby", { operationId: cmd.operationId || "" });
                return res;
            }
            // 实验⑤ + 实机 Bug #3 修复：运行中热换队默认先传七天神像安全点；严格依据 switchPartySafe 返回值写 applied 或 failed，绝不把失败写成 applied！
            const ok = await switchPartySafe(String(cmd.partyName), mode === "running");
            recordCommandAck(
                cmd.seq,
                t,
                ok ? "applied" : "failed",
                ok ? `party=${cmd.partyName}` : `party_switch_failed:${cmd.partyName}`,
                { operationId: cmd.operationId || "", observedValue: ok ? String(cmd.partyName) : "" }
            );
            return res;
        }

        if (t === "LOGOUT_TO_GATE") {
            if (mode === "gate_standby") {
                recordCommandAck(cmd.seq, t, "noop", "already_in_gate_standby");
                return res;
            }
            const loOk = await logoutToGateSafe();
            if (!loOk) {
                logApi.info("[HUD_SCHEDULER] GATE_LOGOUT_FAILED");
                recordCommandAck(cmd.seq, t, "rejected", "gate_logout_failed");
                return res;
            }
            if (mode === "running" && activeCtx && activeCtx.task) {
                interruptStack.push({
                    ...activeCtx.task,
                    remainingMs: activeCtx.deadlineMs > 0 ? Math.max(60000, activeCtx.deadlineMs - Date.now()) : 0,
                    nextIdx: activeCtx.routeIdx
                });
            }
            standbyOnComplete = true;
            recordCommandAck(cmd.seq, t, "applied", "entered_gate_standby");
            if (!(await waitInGateStandbyLoop())) {
                res.cancelled = true;
                return res;
            }
            if (mode === "running") {
                res.wasInterruptedOut = true;
                res.breakLoop = true;
            } else if (nextImmediateTask || interruptStack.length > 0 || pendingQueue.length > 0) {
                res.wakeUp = true;
            }
            return res;
        }

        if (t === "UPDATE_QUEUED_STAGE") {
            const targetSid = String(cmd.stageId || "").trim();
            if (!targetSid) {
                recordCommandAck(cmd.seq, t, "rejected", "missing_stage_id");
                return res;
            }
            const idx = pendingQueue.findIndex(q => q && q.stageId === targetSid);
            if (idx < 0) {
                recordCommandAck(cmd.seq, t, "noop", "stage_not_in_queue", "", targetSid);
                return res;
            }
            const st = pendingQueue[idx];
            if (typeof cmd.targetItemCount === "number" && cmd.targetItemCount >= 0) {
                st.targetItemCount = Math.floor(cmd.targetItemCount);
                if (st.targetItemCount > 0 && !st.targetItemName) st.targetItemName = st.groupName;
            }
            if (typeof cmd.durationMinutes === "number" && cmd.durationMinutes >= 0) {
                st.durationMinutes = Math.floor(cmd.durationMinutes);
            }
            if (typeof cmd.goalMode === "string" && cmd.goalMode.trim()) {
                st.goalMode = cmd.goalMode.trim().toLowerCase();
            }
            logApi.info(`[HUD_SCHEDULER] STAGE_UPDATED STAGE_ID="${sanitizeLogToken(targetSid)}" GROUP="${sanitizeLogToken(st.groupName)}" COUNT=${st.targetItemCount} MIN=${st.durationMinutes}`);
            recordCommandAck(cmd.seq, t, "applied", "queued_stage_updated", `${st.groupName}:${st.targetItemCount}`, targetSid);
            return res;
        }

        if (t === "UPDATE_ACTIVE_STAGE") {
            const targetSid = String(cmd.stageId || "").trim();
            if (mode !== "running" || !activeCtx || !activeCtx.task) {
                recordCommandAck(cmd.seq, t, "rejected", `unsupported_in_${mode}`, "", targetSid);
                return res;
            }
            if (targetSid && activeCtx.task.stageId !== targetSid) {
                recordCommandAck(cmd.seq, t, "noop", "stage_not_active", "", targetSid);
                return res;
            }
            const st = activeCtx.task;
            if (typeof cmd.targetItemCount === "number" && cmd.targetItemCount >= 0) {
                st.targetItemCount = Math.floor(cmd.targetItemCount);
                if (st.targetItemCount > 0 && !st.targetItemName) st.targetItemName = st.groupName;
            }
            if (typeof cmd.durationMinutes === "number" && cmd.durationMinutes >= 0) {
                st.durationMinutes = Math.floor(cmd.durationMinutes);
            }
            if (typeof cmd.goalMode === "string" && cmd.goalMode.trim()) {
                st.goalMode = cmd.goalMode.trim().toLowerCase();
            }
            logApi.info(`[HUD_SCHEDULER] STAGE_UPDATED STAGE_ID="${sanitizeLogToken(st.stageId)}" GROUP="${sanitizeLogToken(st.groupName)}" COUNT=${st.targetItemCount} MIN=${st.durationMinutes}`);
            recordCommandAck(cmd.seq, t, "applied", "active_stage_updated", `${st.groupName}:${st.targetItemCount}`, st.stageId);
            res.activeStageUpdated = true;
            return res;
        }

        if (t === "RESUME_STACK" || t === "SKIP_STAGE") {
            if (mode === "running" && activeCtx && activeCtx.task) {
                logApi.info(`[HUD_SCHEDULER] STAGE_SKIPPED GROUP="${sanitizeLogToken(activeCtx.task.groupName)}" DONE=${activeCtx.routeIdx}`);
                res.breakLoop = true;
                recordCommandAck(cmd.seq, t, "applied", "stage_skipped");
            } else {
                recordCommandAck(cmd.seq, t, "rejected", `unsupported_in_${mode}`);
            }
            return res;
        }

        recordCommandAck(cmd.seq, t, "rejected", "unknown_command_type");
        return res;
    }

    async function waitInGateStandbyLoop() {
        writeRuntimeMirror("gate_standby", null, 0, interruptStack, pendingQueue, true, lastCmdSeq, activeTriggers);
        let wantEnterGate = false;
        let idleRetryTicks = 0;
        while (true) {
            try { await sleepFn(2500); } catch (_) {
                persistInterruptedSession(null, 0, 0);
                writeRuntimeMirror("cancelled", null, 0, interruptStack, pendingQueue, false, lastCmdSeq, activeTriggers);
                logApi.info("[HUD_SCHEDULER] CANCELLED GATE_STANDBY");
                return false;
            }
            let receivedNewTrigger = false;
            for (const gc of pullNewCommands()) {
                const outcome = await handleSharedCommand("gate_standby", gc, null);
                if (outcome.cancelled) return false;
                if (outcome.wantEnterGate) {
                    wantEnterGate = true;
                    receivedNewTrigger = true;
                }
                writeRuntimeMirror("gate_standby", null, 0, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
            }

            // V2-Bug-14 修复：统一检查进门返回值，进门失败绝不在门外空跑，并按间隔自动重试直到成功或取消！
            const hasPendingWork = wantEnterGate || Boolean(nextImmediateTask) || pendingQueue.length > 0;
            if (hasPendingWork && (receivedNewTrigger || ++idleRetryTicks >= 6)) {
                idleRetryTicks = 0;
                const entered = await enterFromGateSafe();
                if (entered) return true;
                logApi.info("[HUD_SCHEDULER] GATE_ENTER_FAILED");
                writeRuntimeMirror("gate_standby", null, 0, interruptStack, pendingQueue, true, lastCmdSeq, activeTriggers);
            }
        }
    }

    writeRuntimeMirror("running", pendingQueue[0] || null, 0, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);

    if (hasStartupAction) {
        const saType = String(initialPlan.startupAction.type || "").toUpperCase();
        if (saType === "LOGOUT_TO_GATE") {
            standbyOnComplete = true;
            let loggedOut = false;
            try { loggedOut = await logoutToGateSafe(); } catch (err) {
                if (isCancelError(err)) {
                    writeRuntimeMirror("cancelled", null, 0, interruptStack, pendingQueue, false, lastCmdSeq, activeTriggers);
                    logApi.info("[HUD_SCHEDULER] CANCELLED GATE_STANDBY");
                    return;
                }
            }
            if (!loggedOut) {
                lastStandbyReason = "FAILED";
                logApi.info("[HUD_SCHEDULER] GATE_LOGOUT_FAILED");
            } else {
                if (!(await waitInGateStandbyLoop())) return;
            }
        } else if (saType === "ENTER_FROM_GATE") {
            try { await enterFromGateSafe(); } catch (err) {
                if (isCancelError(err)) {
                    writeRuntimeMirror("cancelled", null, 0, interruptStack, pendingQueue, false, lastCmdSeq, activeTriggers);
                    logApi.info("[HUD_SCHEDULER] CANCELLED ENTER_FROM_GATE");
                    return;
                }
            }
        } else if (saType === "SWITCH_PARTY" && initialPlan.startupAction.partyName) {
            try {
                const swOk = await switchPartySafe(String(initialPlan.startupAction.partyName), false);
                if (pendingQueue.length === 0) lastStandbyReason = swOk ? "PARTY_SWITCHED" : "PARTY_SWITCH_FAILED";
                if (!swOk) {
                    recordGoalResult({
                        operationId: initialPlan.startupAction.operationId || "",
                        stageId: "startup_switch_party",
                        groupName: String(initialPlan.startupAction.partyName),
                        goalMode: "routes",
                        status: "failed",
                        reason: "PARTY_SWITCH_FAILED"
                    });
                }
            } catch (err) {
                if (isCancelError(err)) {
                    writeRuntimeMirror("cancelled", null, 0, interruptStack, pendingQueue, false, lastCmdSeq, activeTriggers);
                    logApi.info("[HUD_SCHEDULER] CANCELLED SWITCH_PARTY");
                    return;
                }
            }
        } else if (saType === "AUTO_ENTER_STANDBY") {
            const accName = sanitizeLogToken(initialPlan.startupAction.accountLabel || "新账号");
            let mainUiReady = false;
            try {
                await genshinApi.returnMainUi();
                mainUiReady = true;
            } catch (err) {
                if (isCancelError(err)) {
                    writeRuntimeMirror("cancelled", null, 0, interruptStack, pendingQueue, false, lastCmdSeq, activeTriggers);
                    logApi.info("[HUD_SCHEDULER] CANCELLED AUTO_ENTER_STANDBY");
                    return;
                }
                logApi.warn("[定时排班] 免密登录「{0}」后 returnMainUi 未确认进大世界: {1}", accName, String(err || ""));
            }
            standbyOnComplete = true;
            lastStandbyReason = mainUiReady ? "ACCOUNT_READY" : "IDLE";
            if (mainUiReady) {
                logApi.info(`[HUD_SCHEDULER] ACCOUNT_READY LABEL="${accName}"`);
            }
        }
    }

    while (true) {
        let task = null;
        let resumedFromInterrupt = false;

        if (nextImmediateTask) {
            task = nextImmediateTask;
            nextImmediateTask = null;
        } else if (interruptStack.length > 0) {
            task = interruptStack.pop();
            resumedFromInterrupt = true;
            logApi.info(
                `[HUD_SCHEDULER] INTERRUPT_POP RESUMING="${sanitizeLogToken(task.groupName)}" NEXT_IDX=${task.nextIdx} REM_MIN=${Math.ceil((task.remainingMs || 0) / 60000)} DEPTH=${interruptStack.length}`
            );
        } else if (pendingQueue.length > 0) {
            task = pendingQueue.shift();
        } else {
            if (!standbyOnComplete) {
                writeRuntimeMirror("done", null, 0, interruptStack, pendingQueue, false, lastCmdSeq, activeTriggers);
                logApi.info(`[HUD_SCHEDULER] ALL_DONE STAGES=${completedStageCount}`);
                return;
            }

            const sbReason = lastStandbyReason || (completedStageCount > 0 ? "COMPLETED" : "IDLE");
            writeRuntimeMirror("standby", null, 0, interruptStack, pendingQueue, true, lastCmdSeq, activeTriggers);
            logApi.info(`[HUD_SCHEDULER] STANDBY WAITING_FOR_REMOTE REASON="${sanitizeLogToken(sbReason)}"`);
            lastStandbyReason = "IDLE";

            let woken = false;
            while (standbyOnComplete && !woken) {
                try { await sleepFn(2500); } catch (_) {
                    persistInterruptedSession(null, 0, 0);
                    writeRuntimeMirror("cancelled", null, 0, interruptStack, pendingQueue, false, lastCmdSeq, activeTriggers);
                    logApi.info("[HUD_SCHEDULER] CANCELLED STANDBY");
                    return;
                }
                for (const cmd of pullNewCommands()) {
                    const outcome = await handleSharedCommand("standby", cmd, null);
                    writeRuntimeMirror("standby", null, 0, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
                    if (outcome.cancelled) return;
                    if (outcome.wakeUp) {
                        woken = true;
                        break;
                    }
                }
            }
            continue;
        }

        if (!task) continue;

        const totalStagesDisplay = Math.max(1, completedStageCount + 1 + pendingQueue.length + interruptStack.length);
        const curStageNum = completedStageCount + 1;
        let nextHint = standbyOnComplete ? "原地待命" : "全部结束";
        if (interruptStack.length > 0) {
            nextHint = "恢复:" + interruptStack[interruptStack.length - 1].groupName;
        } else if (pendingQueue.length > 0) {
            const ns = pendingQueue[0];
            nextHint = ns.groupName + (ns.taskKind === "pathing" ? "(" + formatLimitLabel(ns.durationMinutes) + ")" : "");
        }

        // 分支 A：BetterGI 原生独立任务 (SoloTask)
        if (task.taskKind === "solo") {
            if (task.partyName && task.partyName.trim()) await switchPartySafe(task.partyName);
            logApi.info(`[HUD_SCHEDULER] STAGE ${curStageNum}/${totalStagesDisplay} GROUP="${sanitizeLogToken(task.groupName)}" LIMIT_MIN=0 ROUTES=1 OFFSET=0 NEXT="${sanitizeLogToken(nextHint)}" INTERRUPT=${task.isInterrupt ? 1 : 0}`);
            writeRuntimeMirror("running", task, 0, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
            try {
                const res = await dispatcherApi.runTask(createSoloTask(task.soloTaskName));
                const statusText = formatRewardObject(res);
                completedStageCount++;
                lastStandbyReason = "COMPLETED";
                writeRuntimeMirror("running", task, 1, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
                logApi.info(`[HUD_SCHEDULER] SOLO_DONE NAME="${sanitizeLogToken(task.groupName)}" STATUS="${sanitizeLogToken(statusText)}"`);
                activeTriggers = applyActiveTriggers(activeTriggers);
            } catch (err) {
                if (isCancelError(err)) {
                    // V2-Bug-13 修复：独立任务被 F10 打断时同样落盘挂起栈与剩余队列！
                    persistInterruptedSession(task, 0, 0);
                    writeRuntimeMirror("cancelled", task, 0, interruptStack, pendingQueue, false, lastCmdSeq, activeTriggers);
                    logApi.info(`[HUD_SCHEDULER] CANCELLED GROUP="${sanitizeLogToken(task.groupName)}"`);
                    return;
                }
                const errText = sanitizeLogToken(String(err || "执行异常"));
                lastStandbyReason = "FAILED";
                logApi.info(`[HUD_SCHEDULER] SOLO_DONE NAME="${sanitizeLogToken(task.groupName)}" STATUS="异常: ${errText}"`);
                activeTriggers = applyActiveTriggers(activeTriggers);
            }
            continue;
        }

        // 分支 B：原生背包真实库存盘点 (CountInventoryItem)
        if (task.taskKind === "inventory") {
            const targetItems = Array.isArray(task.inventoryItemNames) ? task.inventoryItemNames : [];
            logApi.info(`[HUD_SCHEDULER] STAGE ${curStageNum}/${totalStagesDisplay} GROUP="${sanitizeLogToken(task.groupName)}" LIMIT_MIN=0 ROUTES=1 OFFSET=0 NEXT="${sanitizeLogToken(nextHint)}" INTERRUPT=${task.isInterrupt ? 1 : 0}`);
            writeRuntimeMirror("running", task, 0, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
            try {
                const counts = await dispatcherApi.runTask(createSoloTask("CountInventoryItem", { itemNames: targetItems }));
                const lines = [];
                const record = {};
                for (const name of targetItems) {
                    const cnt = (counts && typeof counts[name] === "number") ? counts[name] : 0;
                    record[name] = cnt;
                    lines.push(`${name}: ${cnt}个`);
                }
                const summary = lines.length > 0 ? lines.join(" | ") : "未扫描到目标物品";
                writeJsonSafe("inventory_result.json", { updatedAt: new Date().toISOString(), counts: record, summary });
                completedStageCount++;
                lastStandbyReason = "COMPLETED";
                writeRuntimeMirror("running", task, 1, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
                logApi.info(`[HUD_SCHEDULER] INVENTORY_DONE SUMMARY="${sanitizeLogToken(summary)}"`);
                activeTriggers = applyActiveTriggers(activeTriggers);
            } catch (err) {
                if (isCancelError(err)) {
                    // V2-Bug-13 修复：独立任务被 F10 打断时同样落盘挂起栈与剩余队列！
                    persistInterruptedSession(task, 0, 0);
                    writeRuntimeMirror("cancelled", task, 0, interruptStack, pendingQueue, false, lastCmdSeq, activeTriggers);
                    logApi.info(`[HUD_SCHEDULER] CANCELLED GROUP="${sanitizeLogToken(task.groupName)}"`);
                    return;
                }
                const errText = sanitizeLogToken(String(err || "盘点异常"));
                lastStandbyReason = "FAILED";
                logApi.info(`[HUD_SCHEDULER] INVENTORY_DONE SUMMARY="盘点失败(${errText})"`);
                activeTriggers = applyActiveTriggers(activeTriggers);
            }
            continue;
        }

        // 分支 D：V9 参数化自动秘境（支持指定秘境、指定次数/清体力、周日序号、防误消耗脆弱树脂、掉落回执入账）
        if (task.taskKind === "auto_domain") {
            const domainName = task.domainName || task.groupName;
            const cleanParty = sanitizePartyName(task.partyName);
            const roundNum = Math.max(0, Number(task.roundCount || 0));
            logApi.info(`[HUD_SCHEDULER] STAGE ${curStageNum}/${totalStagesDisplay} GROUP="${sanitizeLogToken(task.groupName)}" LIMIT_MIN=0 ROUTES=${Math.max(1, roundNum || 1)} OFFSET=0 NEXT="${sanitizeLogToken(nextHint)}" INTERRUPT=${task.isInterrupt ? 1 : 0}`);
            writeRuntimeMirror("running", task, 0, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
            try {
                const runDomainFn = (dispatcherApi && (dispatcherApi.runAutoDomainTask || dispatcherApi.RunAutoDomainTask))
                    ? (dispatcherApi.runAutoDomainTask || dispatcherApi.RunAutoDomainTask).bind(dispatcherApi)
                    : null;
                let res = null;
                if (runDomainFn && typeof createAutoDomainParam === "function") {
                    const param = createAutoDomainParam(roundNum);
                    if (domainName) param.DomainName = domainName;
                    if (cleanParty) param.PartyName = cleanParty;
                    if (task.sundaySelectedValue) param.SundaySelectedValue = String(task.sundaySelectedValue);
                    param.AutoArtifactSalvage = Boolean(task.autoArtifactSalvage);
                    // 铁律：默认绝不消耗脆弱树脂，仅使用原粹/浓缩树脂清体力
                    param.SpecifyResinUse = false;
                    if ("UseFragileResin" in param) param.UseFragileResin = Boolean(task.allowFragileResin);
                    if ("useFragileResin" in param) param.useFragileResin = Boolean(task.allowFragileResin);
                    res = await runDomainFn(param);
                } else if (domainName && task.requireExactDomain !== false && !task.allowGenericDomainFallback) {
                    // 实验④修复：宿主缺少参数化指定秘境接口且用户未显式授权按当前界面设置运行时，严禁静默降级为无参 AutoDomain 消耗树脂！
                    lastStandbyReason = "FAILED";
                    recordGoalResult({
                        operationId: task.operationId,
                        stageId: task.stageId,
                        groupName: task.groupName,
                        goalMode: "runs",
                        status: "failed",
                        completedRuns: 0,
                        plannedRuns: roundNum,
                        reason: "HOST_LACKS_PARAM_DOMAIN"
                    });
                    writeRuntimeMirror("running", task, 0, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
                    logApi.warn(`[定时排班] 已拦截【${domainName}】：当前宿主不支持指定秘境参数接口，为防止误耗树脂已暂停，等待玩家确认是否改用 BetterGI 当前设置。`);
                    logApi.info(`[HUD_SCHEDULER] SOLO_DONE NAME="${sanitizeLogToken(task.groupName)}" STATUS="已拦截: 当前环境无法保证刷指定秘境(${sanitizeLogToken(domainName)})"`);
                    activeTriggers = applyActiveTriggers(activeTriggers);
                    continue;
                } else {
                    if (cleanParty) {
                        const partyOk = await switchPartySafe(cleanParty, false);
                        if (!partyOk && task.requirePartySwitch) {
                            lastStandbyReason = "FAILED";
                            recordGoalResult({
                                operationId: task.operationId,
                                stageId: task.stageId,
                                groupName: task.groupName,
                                goalMode: "runs",
                                status: "failed",
                                reason: "PARTY_SWITCH_FAILED"
                            });
                            logApi.info(`[HUD_SCHEDULER] SOLO_DONE NAME="${sanitizeLogToken(task.groupName)}" STATUS="失败: 前置换队未成功"`);
                            continue;
                        }
                    }
                    logApi.warn("[定时排班] 已按用户授权降级执行原生 AutoDomain（使用 BetterGI 界面当前所选秘境）。");
                    res = await dispatcherApi.runTask(createSoloTask("AutoDomain"));
                }
                emitRewardsMarker("domain", task.groupName, res);
                const statusText = formatRewardObject(res);
                completedStageCount++;
                lastStandbyReason = "COMPLETED";
                recordGoalResult({
                    operationId: task.operationId,
                    stageId: task.stageId,
                    groupName: task.groupName,
                    goalMode: "runs",
                    status: "achieved",
                    completedRuns: roundNum > 0 ? roundNum : 1,
                    plannedRuns: roundNum,
                    reason: statusText
                });
                writeRuntimeMirror("running", task, Math.max(1, roundNum || 1), interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
                logApi.info(`[HUD_SCHEDULER] SOLO_DONE NAME="${sanitizeLogToken(task.groupName)}" STATUS="${sanitizeLogToken(statusText)}"`);
                activeTriggers = applyActiveTriggers(activeTriggers);
            } catch (err) {
                if (isCancelError(err)) {
                    persistInterruptedSession(task, 0, 0);
                    writeRuntimeMirror("cancelled", task, 0, interruptStack, pendingQueue, false, lastCmdSeq, activeTriggers);
                    logApi.info(`[HUD_SCHEDULER] CANCELLED GROUP="${sanitizeLogToken(task.groupName)}"`);
                    return;
                }
                const errText = sanitizeLogToken(String(err || "秘境执行异常"));
                lastStandbyReason = "FAILED";
                logApi.info(`[HUD_SCHEDULER] SOLO_DONE NAME="${sanitizeLogToken(task.groupName)}" STATUS="异常: ${errText}"`);
                activeTriggers = applyActiveTriggers(activeTriggers);
            }
            continue;
        }

        // 分支 E：V9 参数化自动地脉花（摩拉/经验书、国家、次数/清体力、战斗队 + 好感队自动协同）
        if (task.taskKind === "auto_leyline") {
            const count = Math.max(0, Number(task.roundCount || 0));
            const country = task.leyLineCountry || "蒙德";
            const leyType = task.leyLineType || "藏金之花";
            const cleanTeam = sanitizePartyName(task.partyName);
            const cleanFriend = sanitizePartyName(task.friendshipPartyName);
            logApi.info(`[HUD_SCHEDULER] STAGE ${curStageNum}/${totalStagesDisplay} GROUP="${sanitizeLogToken(task.groupName)}" LIMIT_MIN=0 ROUTES=${Math.max(1, count || 1)} OFFSET=0 NEXT="${sanitizeLogToken(nextHint)}" INTERRUPT=${task.isInterrupt ? 1 : 0}`);
            writeRuntimeMirror("running", task, 0, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
            try {
                const runLeyFn = (dispatcherApi && (dispatcherApi.runAutoLeyLineOutcropTask || dispatcherApi.RunAutoLeyLineOutcropTask))
                    ? (dispatcherApi.runAutoLeyLineOutcropTask || dispatcherApi.RunAutoLeyLineOutcropTask).bind(dispatcherApi)
                    : null;
                let res = null;
                if (runLeyFn && typeof createAutoLeyLineParam === "function") {
                    const param = createAutoLeyLineParam(count > 0 ? count : 1, country, leyType);
                    if (cleanTeam) {
                        param.team = cleanTeam;
                        if ("Team" in param) param.Team = cleanTeam;
                    }
                    if (cleanFriend) {
                        param.friendshipTeam = cleanFriend;
                        if ("FriendshipTeam" in param) param.FriendshipTeam = cleanFriend;
                    }
                    param.isResinExhaustionMode = (count <= 0);
                    param.useFragileResin = Boolean(task.allowFragileResin);
                    if ("UseFragileResin" in param) param.UseFragileResin = Boolean(task.allowFragileResin);
                    res = await runLeyFn(param);
                } else {
                    if (cleanTeam) await switchPartySafe(cleanTeam);
                    logApi.warn("[定时排班] 当前 BetterGI 版本不支持参数化 AutoLeyLineOutcropParam，已优雅降级执行原生 AutoLeyLineOutcrop。");
                    res = await dispatcherApi.runTask(createSoloTask("AutoLeyLineOutcrop"));
                }
                emitRewardsMarker("leyline", task.groupName, res);
                const statusText = formatRewardObject(res);
                completedStageCount++;
                lastStandbyReason = "COMPLETED";
                writeRuntimeMirror("running", task, Math.max(1, count || 1), interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
                logApi.info(`[HUD_SCHEDULER] SOLO_DONE NAME="${sanitizeLogToken(task.groupName)}" STATUS="${sanitizeLogToken(statusText)}"`);
                activeTriggers = applyActiveTriggers(activeTriggers);
            } catch (err) {
                if (isCancelError(err)) {
                    persistInterruptedSession(task, 0, 0);
                    writeRuntimeMirror("cancelled", task, 0, interruptStack, pendingQueue, false, lastCmdSeq, activeTriggers);
                    logApi.info(`[HUD_SCHEDULER] CANCELLED GROUP="${sanitizeLogToken(task.groupName)}"`);
                    return;
                }
                const errText = sanitizeLogToken(String(err || "地脉执行异常"));
                lastStandbyReason = "FAILED";
                logApi.info(`[HUD_SCHEDULER] SOLO_DONE NAME="${sanitizeLogToken(task.groupName)}" STATUS="异常: ${errText}"`);
                activeTriggers = applyActiveTriggers(activeTriggers);
            }
            continue;
        }

        // 分支 F：V9 参数化 40 体力首领 BOSS（支持指定首领、次数、攻坚队、战后回神像、掉落回执入账）
        if (task.taskKind === "auto_boss") {
            const bossName = task.bossName || task.groupName;
            const runCount = Math.max(1, Number(task.roundCount || 1));
            const cleanTeam = sanitizePartyName(task.partyName);
            logApi.info(`[HUD_SCHEDULER] STAGE ${curStageNum}/${totalStagesDisplay} GROUP="${sanitizeLogToken(task.groupName)}" LIMIT_MIN=0 ROUTES=${runCount} OFFSET=0 NEXT="${sanitizeLogToken(nextHint)}" INTERRUPT=${task.isInterrupt ? 1 : 0}`);
            writeRuntimeMirror("running", task, 0, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
            try {
                const runBossFn = (dispatcherApi && (dispatcherApi.runAutoBossTask || dispatcherApi.RunAutoBossTask))
                    ? (dispatcherApi.runAutoBossTask || dispatcherApi.RunAutoBossTask).bind(dispatcherApi)
                    : null;
                let res = null;
                if (runBossFn && typeof createAutoBossParam === "function") {
                    const param = createAutoBossParam();
                    param.bossName = bossName;
                    if ("BossName" in param) param.BossName = bossName;
                    if (cleanTeam) {
                        param.teamName = cleanTeam;
                        if ("TeamName" in param) param.TeamName = cleanTeam;
                    }
                    param.runCount = runCount;
                    if ("RunCount" in param) param.RunCount = runCount;
                    param.returnToStatueAfterEachRound = true;
                    param.useFragileResin = Boolean(task.allowFragileResin);
                    res = await runBossFn(param);
                } else {
                    throw new Error("当前 BetterGI 版本暂未内置 AutoBossParam 接口，请升级 BetterGI 后再执行参数化首领讨伐。");
                }
                emitRewardsMarker("boss", task.groupName, res);
                const statusText = formatRewardObject(res);
                completedStageCount++;
                lastStandbyReason = "COMPLETED";
                writeRuntimeMirror("running", task, runCount, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
                logApi.info(`[HUD_SCHEDULER] SOLO_DONE NAME="${sanitizeLogToken(task.groupName)}" STATUS="${sanitizeLogToken(statusText)}"`);
                activeTriggers = applyActiveTriggers(activeTriggers);
            } catch (err) {
                if (isCancelError(err)) {
                    persistInterruptedSession(task, 0, 0);
                    writeRuntimeMirror("cancelled", task, 0, interruptStack, pendingQueue, false, lastCmdSeq, activeTriggers);
                    logApi.info(`[HUD_SCHEDULER] CANCELLED GROUP="${sanitizeLogToken(task.groupName)}"`);
                    return;
                }
                const errText = sanitizeLogToken(String(err || "首领讨伐异常"));
                lastStandbyReason = "FAILED";
                logApi.info(`[HUD_SCHEDULER] SOLO_DONE NAME="${sanitizeLogToken(task.groupName)}" STATUS="异常: ${errText}"`);
                activeTriggers = applyActiveTriggers(activeTriggers);
            }
            continue;
        }

        // 分支 G：V9 幽境危战 (AutoStygianOnslaught)
        if (task.taskKind === "auto_stygian") {
            const cleanTeam = sanitizePartyName(task.partyName);
            logApi.info(`[HUD_SCHEDULER] STAGE ${curStageNum}/${totalStagesDisplay} GROUP="${sanitizeLogToken(task.groupName)}" LIMIT_MIN=0 ROUTES=1 OFFSET=0 NEXT="${sanitizeLogToken(nextHint)}" INTERRUPT=${task.isInterrupt ? 1 : 0}`);
            writeRuntimeMirror("running", task, 0, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
            try {
                if (cleanTeam) await switchPartySafe(cleanTeam);
                const runStygianFn = (dispatcherApi && (dispatcherApi.runAutoStygianOnslaughtTask || dispatcherApi.RunAutoStygianOnslaughtTask))
                    ? (dispatcherApi.runAutoStygianOnslaughtTask || dispatcherApi.RunAutoStygianOnslaughtTask).bind(dispatcherApi)
                    : null;
                let res = null;
                if (runStygianFn && typeof createAutoStygianParam === "function") {
                    res = await runStygianFn(createAutoStygianParam());
                } else {
                    res = await dispatcherApi.runTask(createSoloTask("AutoStygianOnslaught"));
                }
                emitRewardsMarker("stygian", task.groupName, res);
                const statusText = formatRewardObject(res);
                completedStageCount++;
                lastStandbyReason = "COMPLETED";
                writeRuntimeMirror("running", task, 1, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
                logApi.info(`[HUD_SCHEDULER] SOLO_DONE NAME="${sanitizeLogToken(task.groupName)}" STATUS="${sanitizeLogToken(statusText)}"`);
                activeTriggers = applyActiveTriggers(activeTriggers);
            } catch (err) {
                if (isCancelError(err)) {
                    persistInterruptedSession(task, 0, 0);
                    writeRuntimeMirror("cancelled", task, 0, interruptStack, pendingQueue, false, lastCmdSeq, activeTriggers);
                    logApi.info(`[HUD_SCHEDULER] CANCELLED GROUP="${sanitizeLogToken(task.groupName)}"`);
                    return;
                }
                const errText = sanitizeLogToken(String(err || "幽境危战异常"));
                lastStandbyReason = "FAILED";
                logApi.info(`[HUD_SCHEDULER] SOLO_DONE NAME="${sanitizeLogToken(task.groupName)}" STATUS="异常: ${errText}"`);
                activeTriggers = applyActiveTriggers(activeTriggers);
            }
            continue;
        }

        // 分支 H：V10 一键领取历练点奖励（A09 修复：严格区分 BetterGI 0.67.0 显式返回 false 与 0.66.0 void/undefined，绝不将失败当成功！）
        if (task.taskKind === "claim_daily") {
            logApi.info(`[HUD_SCHEDULER] STAGE ${curStageNum}/${totalStagesDisplay} GROUP="${sanitizeLogToken(task.groupName)}" LIMIT_MIN=0 ROUTES=1 OFFSET=0 NEXT="${sanitizeLogToken(nextHint)}" INTERRUPT=${task.isInterrupt ? 1 : 0}`);
            writeRuntimeMirror("running", task, 0, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
            try {
                let claimResult = undefined;
                if (genshinApi && typeof genshinApi.claimEncounterPointsRewards === "function") {
                    claimResult = await genshinApi.claimEncounterPointsRewards();
                } else {
                    throw new Error("当前 BetterGI 版本暂不支持 claimEncounterPointsRewards 接口");
                }
                if (claimResult === false) {
                    lastStandbyReason = "FAILED";
                    writeRuntimeMirror("running", task, 0, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
                    logApi.info(`[HUD_SCHEDULER] SOLO_DONE NAME="${sanitizeLogToken(task.groupName)}" STATUS="失败: 历练点奖励领取返回 false（可能未满足条件或未识别到可领奖励）"`);
                    activeTriggers = applyActiveTriggers(activeTriggers);
                } else {
                    completedStageCount++;
                    lastStandbyReason = "COMPLETED";
                    writeRuntimeMirror("running", task, 1, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
                    logApi.info(`[HUD_SCHEDULER] SOLO_DONE NAME="${sanitizeLogToken(task.groupName)}" STATUS="历练点奖励已领取"`);
                    activeTriggers = applyActiveTriggers(activeTriggers);
                }
            } catch (err) {
                if (isCancelError(err)) {
                    persistInterruptedSession(task, 0, 0);
                    writeRuntimeMirror("cancelled", task, 0, interruptStack, pendingQueue, false, lastCmdSeq, activeTriggers);
                    logApi.info(`[HUD_SCHEDULER] CANCELLED GROUP="${sanitizeLogToken(task.groupName)}"`);
                    return;
                }
                const errText = sanitizeLogToken(String(err || "领取历练点异常"));
                lastStandbyReason = "FAILED";
                logApi.info(`[HUD_SCHEDULER] SOLO_DONE NAME="${sanitizeLogToken(task.groupName)}" STATUS="异常: ${errText}"`);
                activeTriggers = applyActiveTriggers(activeTriggers);
            }
            continue;
        }

        // 分支 C：大世界地图追踪路线 (Pathing)
        if (!task.routes || task.routes.length === 0) continue;

        let startIdx = 0;
        if (resumedFromInterrupt && task.nextIdx >= 0) {
            startIdx = task.nextIdx;
        } else if (resumeEnabled && !task.isInterrupt && typeof progressMap[task.groupName] === "number" && progressMap[task.groupName] > 0) {
            startIdx = progressMap[task.groupName];
        }
        if (startIdx >= task.routes.length) {
            startIdx = 0;
            progressMap[task.groupName] = 0;
            writeJsonSafe("progress.json", progressMap);
        }

        if (task.partyName && task.partyName.trim()) {
            const partySwitched = await switchPartySafe(task.partyName, false);
            if (!partySwitched && task.requirePartySwitch) {
                lastStandbyReason = "FAILED";
                recordGoalResult({
                    operationId: task.operationId,
                    stageId: task.stageId,
                    groupName: task.groupName,
                    itemName: task.targetItemName || task.groupName,
                    goalMode: task.goalMode || "routes",
                    status: "failed",
                    goalCount: task.targetItemCount || 0,
                    reason: "PARTY_SWITCH_FAILED"
                });
                writeRuntimeMirror("running", task, startIdx, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
                logApi.warn(`[定时排班] 阶段【${task.groupName}】前置换队【${task.partyName}】失败，按硬前置约束已暂停执行该阶段。`);
                continue;
            }
        }

        const effLimitMin = resumedFromInterrupt && task.remainingMs > 0
            ? Math.max(1, Math.ceil(task.remainingMs / 60000))
            : task.durationMinutes;
        const stageStartMs = Date.now();
        let deadlineMs = (resumedFromInterrupt && task.remainingMs > 0)
            ? (stageStartMs + task.remainingMs)
            : (task.durationMinutes > 0 ? (stageStartMs + task.durationMinutes * 60 * 1000) : 0);

        logApi.info(`[HUD_SCHEDULER] STAGE ${curStageNum}/${totalStagesDisplay} GROUP="${sanitizeLogToken(task.groupName)}" LIMIT_MIN=${effLimitMin} ROUTES=${task.routes.length} OFFSET=${startIdx} NEXT="${sanitizeLogToken(nextHint)}" INTERRUPT=${task.isInterrupt ? 1 : 0}`);
        writeRuntimeMirror("running", task, startIdx, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);

        let userCancelled = false;
        let wasInterruptedOut = false;
        let finishedAllRoutes = true;
        let targetGoalReached = false;
        let consecutiveFastFailCount = 0;
        let firstUnfinishedFailIdx = -1;

        // Bug-33 + V2-Bug-06 + V8 + V11 目标契约（区分 delta 再采 / stock 凑到 / unverified 未核实 / partial 部分完成）：
        let initialBagCount = -1;
        let lastObservedBagCount = -1;
        let lastBagSyncedGain = 0;
        let succeededSinceLastBagSync = 0;
        const trackItemName = (task.targetItemName || task.groupName || "").trim();
        const getGoalMode = () => (task.goalMode || "delta").toLowerCase();
        const isNeedTargetGoal = () => task.targetItemCount > 0 && Boolean(trackItemName);
        const goalMode = getGoalMode();
        const needTargetGoal = isNeedTargetGoal();
        const bagSyncItem = (task.bagSyncItemName || (needTargetGoal ? trackItemName : "")).trim();
        const monitorItemName = needTargetGoal ? trackItemName : bagSyncItem;
        const needBagMonitor = (needTargetGoal || Boolean(bagSyncItem)) && Boolean(monitorItemName) && typeof createSoloTask === "function";

        if (needBagMonitor) {
            try {
                const initRes = await dispatcherApi.runTask(createSoloTask("CountInventoryItem", { itemNames: [monitorItemName] }));
                if (initRes && typeof initRes[monitorItemName] === "number") {
                    initialBagCount = initRes[monitorItemName];
                    lastObservedBagCount = initialBagCount;
                    if (bagSyncItem) {
                        logApi.info(`[HUD_SCHEDULER] BAG_BASELINE ITEM="${sanitizeLogToken(monitorItemName)}" COUNT=${initialBagCount}`);
                    }
                    if (needTargetGoal && goalMode === "stock" && initialBagCount >= task.targetItemCount) {
                        targetGoalReached = true;
                        finishedAllRoutes = false;
                        logApi.info(`[HUD_SCHEDULER] TARGET_REACHED GROUP="${sanitizeLogToken(task.groupName)}" ITEM="${sanitizeLogToken(monitorItemName)}" GAINED=0 GOAL=${task.targetItemCount}`);
                        recordGoalResult({
                            operationId: task.operationId,
                            stageId: task.stageId,
                            groupName: task.groupName,
                            itemName: monitorItemName,
                            goalMode: "stock",
                            status: "achieved",
                            baselineCount: initialBagCount,
                            finalCount: initialBagCount,
                            gainedCount: 0,
                            goalCount: task.targetItemCount,
                            reason: "stock_already_met"
                        });
                    }
                }
                activeTriggers = applyActiveTriggers(activeTriggers);
            } catch (e) {
                if (isCancelError(e)) {
                    persistInterruptedSession(task, startIdx, deadlineMs > 0 ? Math.max(60000, deadlineMs - Date.now()) : 0);
                    writeRuntimeMirror("cancelled", task, startIdx, interruptStack, pendingQueue, false, lastCmdSeq, activeTriggers);
                    logApi.info(`[HUD_SCHEDULER] CANCELLED GROUP="${sanitizeLogToken(task.groupName)}"`);
                    return;
                }
            }
            if (needTargetGoal && initialBagCount < 0) {
                logApi.warn("[定时排班] 开跑前未能读取【{0}】基准库存，为防已有存量误判达标，本阶段结束后将如实标为「数量未核实」。", monitorItemName);
            }
        }

        async function syncBagAndCheckGoal() {
            if (initialBagCount < 0 || !monitorItemName || typeof createSoloTask !== "function") return "none";
            try {
                const chk = await dispatcherApi.runTask(createSoloTask("CountInventoryItem", { itemNames: [monitorItemName] }));
                activeTriggers = applyActiveTriggers(activeTriggers);
                if (chk && typeof chk[monitorItemName] === "number") {
                    const curCount = chk[monitorItemName];
                    lastObservedBagCount = curCount;
                    const gained = curCount - initialBagCount;
                    if (bagSyncItem && gained > lastBagSyncedGain) {
                        lastBagSyncedGain = gained;
                        logApi.info(`[HUD_SCHEDULER] BAG_SYNC ITEM="${sanitizeLogToken(monitorItemName)}" BEFORE=${initialBagCount} AFTER=${curCount} GAINED=${gained}`);
                    }
                    succeededSinceLastBagSync = 0;
                    const activeGoalMode = getGoalMode();
                    const met = isNeedTargetGoal() && (
                        activeGoalMode === "stock"
                            ? curCount >= task.targetItemCount
                            : gained >= task.targetItemCount
                    );
                    if (met) {
                        targetGoalReached = true;
                        finishedAllRoutes = false;
                        logApi.info(`[HUD_SCHEDULER] TARGET_REACHED GROUP="${sanitizeLogToken(task.groupName)}" ITEM="${sanitizeLogToken(monitorItemName)}" GAINED=${gained} GOAL=${task.targetItemCount}`);
                        recordGoalResult({
                            operationId: task.operationId,
                            stageId: task.stageId,
                            groupName: task.groupName,
                            itemName: monitorItemName,
                            goalMode: activeGoalMode,
                            status: "achieved",
                            baselineCount: initialBagCount,
                            finalCount: curCount,
                            gainedCount: gained,
                            goalCount: task.targetItemCount,
                            reason: activeGoalMode === "stock" ? "stock_reached" : "delta_reached"
                        });
                        return "reached";
                    }
                }
            } catch (e) {
                if (isCancelError(e)) return "cancelled";
            }
            return "ok";
        }

        for (let r = startIdx; !targetGoalReached && r < task.routes.length; r++) {
            if (deadlineMs > 0 && Date.now() >= deadlineMs) {
                const usedMin = Math.round((Date.now() - stageStartMs) / 60000);
                logApi.info(`[HUD_SCHEDULER] STAGE_TIMEUP GROUP="${sanitizeLogToken(task.groupName)}" DONE=${r} USED_MIN=${usedMin}`);
                finishedAllRoutes = false;
                break;
            }

            let breakForCommand = false;
            let activeStageUpdated = false;
            for (const cmd of pullNewCommands()) {
                const outcome = await handleSharedCommand("running", cmd, { task, deadlineMs, routeIdx: r });
                if (outcome.cancelled) return;
                if (outcome.wasInterruptedOut) wasInterruptedOut = true;
                if (outcome.activeStageUpdated) activeStageUpdated = true;
                if (outcome.breakLoop) {
                    finishedAllRoutes = false;
                    breakForCommand = true;
                    writeRuntimeMirror("running", task, r, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
                    break;
                }
                writeRuntimeMirror("running", task, r, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
            }

            if (breakForCommand) break;

            // P1 运行中热改当前阶段参数后：实时同步截止时间并复核是否已按新目标达标，若已达标立刻收工绝不多跑下一条路线！
            if (activeStageUpdated) {
                if (task.durationMinutes > 0) {
                    deadlineMs = stageStartMs + task.durationMinutes * 60000;
                } else {
                    deadlineMs = 0;
                }
                if (isNeedTargetGoal() && initialBagCount >= 0 && lastObservedBagCount >= 0) {
                    const activeGoalMode = getGoalMode();
                    const curGained = lastObservedBagCount - initialBagCount;
                    const metAfterUpdate = activeGoalMode === "stock"
                        ? lastObservedBagCount >= task.targetItemCount
                        : curGained >= task.targetItemCount;
                    if (metAfterUpdate) {
                        targetGoalReached = true;
                        finishedAllRoutes = false;
                        logApi.info(`[HUD_SCHEDULER] TARGET_REACHED GROUP="${sanitizeLogToken(task.groupName)}" ITEM="${sanitizeLogToken(monitorItemName)}" GAINED=${curGained} GOAL=${task.targetItemCount}`);
                        recordGoalResult({
                            operationId: task.operationId,
                            stageId: task.stageId,
                            groupName: task.groupName,
                            itemName: monitorItemName,
                            goalMode: activeGoalMode,
                            status: "achieved",
                            baselineCount: initialBagCount,
                            finalCount: lastObservedBagCount,
                            gainedCount: curGained,
                            goalCount: task.targetItemCount,
                            reason: "goal_reached_after_active_update"
                        });
                        writeRuntimeMirror("running", task, r, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
                        break;
                    }
                }
            }

            const relPath = task.routes[r];
            logApi.info(`[HUD_SCHEDULER] ROUTE ${r + 1}/${task.routes.length} GROUP="${sanitizeLogToken(task.groupName)}"`);
            writeRuntimeMirror("running", task, r, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);

            const routeStartMs = Date.now();
            let routeSucceeded = false;
            try {
                await pathingApi.runFileFromUser(relPath);
                await sleepFn(20);
                routeSucceeded = true;
                consecutiveFastFailCount = 0;
            } catch (err) {
                if (isCancelError(err)) {
                    userCancelled = true;
                    finishedAllRoutes = false;
                    break;
                }
                if (firstUnfinishedFailIdx < 0) firstUnfinishedFailIdx = r;
                if (Date.now() - routeStartMs < 1500) {
                    consecutiveFastFailCount++;
                    if (consecutiveFastFailCount >= 3) {
                        logApi.warn("[定时排班] 连续 3 条路线在 1.5 秒内瞬时报错，触发熔断保护并保留原断点！");
                        userCancelled = true;
                        finishedAllRoutes = false;
                        break;
                    }
                } else {
                    consecutiveFastFailCount = 0;
                }
                logApi.warn("[定时排班] 单条路线执行异常，已保留失败断点位置: {0}", String(err || ""));
            }

            // 仅当本条路线真实成功才推进进度；若前面已有失败点则进度不超过首次失败位置！
            if (routeSucceeded) {
                const safeProg = firstUnfinishedFailIdx >= 0 ? firstUnfinishedFailIdx : (r + 1);
                progressMap[task.groupName] = safeProg;
                writeJsonSafe("progress.json", progressMap);
                succeededSinceLastBagSync++;

                // Bug-33 + V2-Bug-06 + V8：件数目标每条检查；草神扫码净增校准每 N 条检查一次（复用同一次开包）
                const shouldSyncNow = initialBagCount >= 0 && (
                    isNeedTargetGoal() ||
                    (Boolean(bagSyncItem) && succeededSinceLastBagSync >= task.bagSyncInterval)
                );
                if (shouldSyncNow) {
                    const syncOutcome = await syncBagAndCheckGoal();
                    if (syncOutcome === "cancelled") {
                        userCancelled = true;
                        finishedAllRoutes = false;
                        break;
                    }
                    if (syncOutcome === "reached") {
                        writeRuntimeMirror("running", task, r + 1, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
                        break;
                    }
                }
            }
            writeRuntimeMirror("running", task, r + 1, interruptStack, pendingQueue, standbyOnComplete, lastCmdSeq, activeTriggers);
        }

        // V8 阶段收尾核对：若开启草神背包净增校准且距离上次盘点又有成功路线，收尾读一次真实净增补录！
        if (!userCancelled && bagSyncItem && initialBagCount >= 0 && succeededSinceLastBagSync > 0) {
            const finalSync = await syncBagAndCheckGoal();
            if (finalSync === "cancelled") {
                userCancelled = true;
                finishedAllRoutes = false;
            }
        }

        if (userCancelled) {
            const remMs = deadlineMs > 0 ? Math.max(60000, deadlineMs - Date.now()) : 0;
            const curProg = typeof progressMap[task.groupName] === "number" ? progressMap[task.groupName] : startIdx;
            if (isNeedTargetGoal()) {
                recordGoalResult({
                    operationId: task.operationId,
                    stageId: task.stageId,
                    groupName: task.groupName,
                    itemName: monitorItemName,
                    goalMode: getGoalMode(),
                    status: "cancelled",
                    baselineCount: initialBagCount >= 0 ? initialBagCount : null,
                    finalCount: lastObservedBagCount >= 0 ? lastObservedBagCount : null,
                    gainedCount: (initialBagCount >= 0 && lastObservedBagCount >= 0) ? (lastObservedBagCount - initialBagCount) : null,
                    goalCount: task.targetItemCount,
                    reason: "USER_CANCELLED"
                });
            }
            persistInterruptedSession(task, curProg, remMs);
            writeRuntimeMirror("cancelled", task, curProg, interruptStack, pendingQueue, false, lastCmdSeq, activeTriggers);
            logApi.info(`[HUD_SCHEDULER] CANCELLED GROUP="${sanitizeLogToken(task.groupName)}"`);
            return;
        }

        if (!wasInterruptedOut) {
            if (firstUnfinishedFailIdx >= 0 && !targetGoalReached) {
                progressMap[task.groupName] = firstUnfinishedFailIdx;
                writeJsonSafe("progress.json", progressMap);
                lastStandbyReason = "FAILED";
                if (isNeedTargetGoal()) {
                    recordGoalResult({
                        operationId: task.operationId,
                        stageId: task.stageId,
                        groupName: task.groupName,
                        itemName: monitorItemName,
                        goalMode: getGoalMode(),
                        status: (initialBagCount >= 0 && lastObservedBagCount >= 0) ? "partial" : "unverified",
                        baselineCount: initialBagCount >= 0 ? initialBagCount : null,
                        finalCount: lastObservedBagCount >= 0 ? lastObservedBagCount : null,
                        gainedCount: (initialBagCount >= 0 && lastObservedBagCount >= 0) ? (lastObservedBagCount - initialBagCount) : null,
                        goalCount: task.targetItemCount,
                        reason: "ROUTE_FAILED"
                    });
                }
                logApi.info(`[HUD_SCHEDULER] GROUP_INCOMPLETE GROUP="${sanitizeLogToken(task.groupName)}" FAILED_AT=${firstUnfinishedFailIdx}`);
            } else {
                completedStageCount++;
                if (task.isInterrupt) {
                    logApi.info(`[HUD_SCHEDULER] INTERRUPT_DONE GROUP="${sanitizeLogToken(task.groupName)}"`);
                }
                if (targetGoalReached) {
                    lastStandbyReason = "COMPLETED";
                } else if (finishedAllRoutes && (progressMap[task.groupName] || 0) >= task.routes.length) {
                    progressMap[task.groupName] = 0;
                    writeJsonSafe("progress.json", progressMap);
                    // 实验①③修复：保留正确的路线组完成标记（供 48h 冷却使用），但独立如实产出玩家目标结果（partial / unverified）！
                    logApi.info(`[HUD_SCHEDULER] GROUP_COMPLETED GROUP="${sanitizeLogToken(task.groupName)}"`);
                    if (isNeedTargetGoal()) {
                        const finalGoalMode = getGoalMode();
                        if (initialBagCount < 0 || lastObservedBagCount < 0) {
                            lastStandbyReason = "UNVERIFIED";
                            recordGoalResult({
                                operationId: task.operationId,
                                stageId: task.stageId,
                                groupName: task.groupName,
                                itemName: monitorItemName,
                                goalMode: finalGoalMode,
                                status: "unverified",
                                baselineCount: null,
                                finalCount: null,
                                gainedCount: null,
                                goalCount: task.targetItemCount,
                                reason: "INVENTORY_UNAVAILABLE"
                            });
                        } else {
                            const finalGain = lastObservedBagCount - initialBagCount;
                            const metAtEnd = finalGoalMode === "stock"
                                ? lastObservedBagCount >= task.targetItemCount
                                : finalGain >= task.targetItemCount;
                            lastStandbyReason = metAtEnd ? "COMPLETED" : "PARTIAL";
                            recordGoalResult({
                                operationId: task.operationId,
                                stageId: task.stageId,
                                groupName: task.groupName,
                                itemName: monitorItemName,
                                goalMode: finalGoalMode,
                                status: metAtEnd ? "achieved" : "partial",
                                baselineCount: initialBagCount,
                                finalCount: lastObservedBagCount,
                                gainedCount: finalGain,
                                goalCount: task.targetItemCount,
                                reason: metAtEnd ? "goal_met_at_route_end" : "routes_exhausted_short_of_goal"
                            });
                        }
                    } else {
                        lastStandbyReason = "COMPLETED";
                    }
                }
            }
        }
    }
}

// Node.js 离线单元测试导出钩子 vs BetterGI 宿主沙箱直接执行
if (typeof module !== "undefined" && module.exports) {
    module.exports = {
        ENGINE_VERSION,
        isCancelError,
        sanitizeLogToken,
        formatLimitLabel,
        normalizeStage,
        computePlanSignature,
        computeInitialCmdWatermark,
        createDefaultWorldVerifier,
        runSchedulerEngine
    };
} else {
    (async function () {
        const capFn = typeof captureGameRegion === "function" ? captureGameRegion : null;
        const roApi = typeof RecognitionObject !== "undefined" ? RecognitionObject : null;
        await runSchedulerEngine({
            fileApi: file,
            logApi: log,
            genshinApi: genshin,
            dispatcherApi: dispatcher,
            pathingApi: pathingScript,
            sleepFn: sleep,
            clickFn: click,
            keyPressFn: keyPress,
            setGameMetricsFn: setGameMetrics,
            createSoloTask: (name, args) => args ? new SoloTask(name, args) : new SoloTask(name),
            createRealtimeTimer: (name) => new RealtimeTimer(name),
            createAutoDomainParam: typeof AutoDomainParam === "function" ? (roundNum) => new AutoDomainParam(roundNum) : null,
            createAutoLeyLineParam: typeof AutoLeyLineOutcropParam === "function" ? (count, country, type) => new AutoLeyLineOutcropParam(count, country, type) : null,
            createAutoBossParam: typeof AutoBossParam === "function" ? () => new AutoBossParam() : null,
            createAutoStygianParam: typeof AutoStygianOnslaughtParam === "function" ? () => new AutoStygianOnslaughtParam() : null,
            captureGameRegionFn: capFn,
            recognitionObjectApi: roApi,
            verifyStillInWorldFn: createDefaultWorldVerifier(capFn, roApi)
        });
    })();
}
