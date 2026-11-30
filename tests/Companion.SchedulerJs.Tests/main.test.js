const assert = require("assert");
const path = require("path");

const engine = require(path.resolve(__dirname, "../../src/Companion.Infrastructure/SchedulerEngine/main.js"));

function createMockHost(initialFiles, options = {}) {
    const fsMem = Object.assign({}, initialFiles);
    const logs = [];
    const switchedParties = [];
    const executedRoutes = [];

    const fileApi = {
        readTextSync(name) {
            if (!(name in fsMem)) throw new Error("ENOENT: " + name);
            return fsMem[name];
        },
        writeTextSync(name, content) {
            fsMem[name] = String(content);
            return true;
        }
    };

    const logApi = {
        info(msg, ...args) { logs.push(formatMsg(msg, args)); },
        warn(msg, ...args) { logs.push("WARN:" + formatMsg(msg, args)); },
        error(msg, ...args) { logs.push("ERR:" + formatMsg(msg, args)); }
    };

    function formatMsg(msg, args) {
        let out = String(msg);
        args.forEach((a, i) => { out = out.replace(`{${i}}`, String(a)); });
        return out;
    }

    const pathingApi = {
        async runFileFromUser(relPath) {
            executedRoutes.push(relPath);
            if (options.onRoute) {
                return await options.onRoute(relPath, fsMem);
            }
        }
    };

    const genshinApi = {
        async switchParty(name) {
            switchedParties.push(name);
            if (options.onSwitchParty) return await options.onSwitchParty(name);
            return true;
        },
        async tpToStatueOfTheSeven() { return true; },
        async returnMainUi() { return true; }
    };

    const dispatcherApi = {
        async runTask(task) {
            if (options.onSoloTask) return await options.onSoloTask(task);
            return { ok: true };
        },
        addTimer() {},
        clearAllTriggers() {}
    };

    const sleepFn = async () => {
        if (options.onSleep) await options.onSleep(fsMem);
    };

    return {
        fsMem,
        logs,
        switchedParties,
        executedRoutes,
        host: {
            fileApi,
            logApi,
            genshinApi,
            dispatcherApi,
            pathingApi,
            sleepFn,
            clickFn: () => {},
            keyPressFn: () => {},
            setGameMetricsFn: () => {},
            createSoloTask: (name, args) => ({ name, args }),
            createRealtimeTimer: (name) => ({ name })
        }
    };
}

async function runAllTests() {
    let passed = 0;

    // 1. 引擎版本与纯辅助函数校验
    assert.strictEqual(engine.ENGINE_VERSION, 9, "ENGINE_VERSION 必须为 9");
    assert.strictEqual(engine.isCancelError(new Error("TaskCanceledException")), true);
    assert.strictEqual(engine.isCancelError(new Error("等待原神窗口获取焦点超时")), false);
    assert.strictEqual(engine.isCancelError(new Error("nonstop network warning")), false, "Bug-30: 普通 stop 字样不应误判为 F10 取消");
    assert.strictEqual(engine.formatLimitLabel(90), "1.5h");
    assert.strictEqual(engine.formatLimitLabel(30), "30分");
    assert.strictEqual(engine.formatLimitLabel(0), "不限时");
    passed++;
    console.log("  [PASS] 1. 引擎版本守卫与辅助纯函数校验");

    // 2. 正常完整刷完 2 条路线 -> 输出 GROUP_COMPLETED 并重置 progress 为 0
    {
        const mock = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: true,
                standbyOnComplete: false,
                stages: [
                    { groupName: "慕风蘑菇", taskKind: "pathing", durationMinutes: 0, routes: ["r1.json", "r2.json"] }
                ]
            })
        });
        await engine.runSchedulerEngine(mock.host);
        assert.deepStrictEqual(mock.executedRoutes, ["r1.json", "r2.json"]);
        assert.ok(mock.logs.some(l => l.includes('[HUD_SCHEDULER] GROUP_COMPLETED GROUP="慕风蘑菇"')), "必须输出 GROUP_COMPLETED");
        const prog = JSON.parse(mock.fsMem["progress.json"]);
        assert.strictEqual(prog["慕风蘑菇"], 0, "完整刷完后断点必须归零");
        passed++;
        console.log("  [PASS] 2. 正常完成全部路线 -> 输出 GROUP_COMPLETED 且断点归零");
    }

    // 3. 路线 1 抛错失败 -> 严禁假报 GROUP_COMPLETED，必须输出 GROUP_INCOMPLETE 且保留断点在失败位置！
    {
        const mock = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: true,
                standbyOnComplete: false,
                stages: [
                    { groupName: "落落莓", taskKind: "pathing", durationMinutes: 0, routes: ["a1.json", "a2.json"] }
                ]
            })
        }, {
            onRoute: async (rel) => {
                if (rel === "a1.json") throw new Error("模拟超时失败");
            }
        });
        await engine.runSchedulerEngine(mock.host);
        assert.ok(!mock.logs.some(l => l.includes("GROUP_COMPLETED")), "存在失败路线时严禁假报 GROUP_COMPLETED！");
        assert.ok(mock.logs.some(l => l.includes('[HUD_SCHEDULER] GROUP_INCOMPLETE GROUP="落落莓" FAILED_AT=0')), "必须输出 GROUP_INCOMPLETE 且指向失败索引 0");
        const prog = JSON.parse(mock.fsMem["progress.json"]);
        assert.strictEqual(prog["落落莓"], 0, "进度必须停留在首次失败点 0，绝不跳过");
        passed++;
        console.log("  [PASS] 3. 路线报错拦截 -> 绝不假报 GROUP_COMPLETED，输出 GROUP_INCOMPLETE 并保留断点");
    }

    // 4. 运行中热队列 INTERRUPT 插队压栈 -> 跑完插队自动 INTERRUPT_POP 恢复原任务！
    {
        let injected = false;
        const mock = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: true,
                standbyOnComplete: false,
                stages: [
                    { groupName: "长期刷怪", taskKind: "pathing", durationMinutes: 0, routes: ["m1.json", "m2.json"] }
                ]
            })
        }, {
            onRoute: async (rel, fsMem) => {
                if (rel === "m1.json" && !injected) {
                    injected = true;
                    fsMem["command_queue.json"] = JSON.stringify({
                        commands: [
                            {
                                seq: 101,
                                type: "INTERRUPT",
                                stage: { groupName: "紧急特产", taskKind: "pathing", durationMinutes: 0, routes: ["u1.json"] }
                            }
                        ]
                    });
                }
            }
        });
        await engine.runSchedulerEngine(mock.host);
        assert.deepStrictEqual(mock.executedRoutes, ["m1.json", "u1.json", "m2.json"]);
        assert.ok(mock.logs.some(l => l.includes('INTERRUPT_PUSH NEW="紧急特产" SUSPENDED="长期刷怪"')));
        assert.ok(mock.logs.some(l => l.includes('INTERRUPT_POP RESUMING="长期刷怪"')));
        assert.ok(mock.logs.some(l => l.includes('GROUP_COMPLETED GROUP="紧急特产"')));
        assert.ok(mock.logs.some(l => l.includes('GROUP_COMPLETED GROUP="长期刷怪"')));
        passed++;
        console.log("  [PASS] 4. 热队列 INTERRUPT 压栈插队 -> 完成后自动弹栈无缝恢复原任务");
    }

    // 5. startupAction=SWITCH_PARTY 换队后自动接力刷配置组路线（根治换队停任务！）
    {
        const mock = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: true,
                standbyOnComplete: false,
                startupAction: { type: "SWITCH_PARTY", partyName: "妮露绽放队" },
                stages: [
                    { groupName: "遗迹守卫", taskKind: "pathing", durationMinutes: 0, routes: ["g1.json", "g2.json"] }
                ]
            })
        });
        await engine.runSchedulerEngine(mock.host);
        assert.deepStrictEqual(mock.switchedParties, ["妮露绽放队"]);
        assert.deepStrictEqual(mock.executedRoutes, ["g1.json", "g2.json"]);
        assert.ok(mock.logs.some(l => l.includes('GROUP_COMPLETED GROUP="遗迹守卫"')));
        passed++;
        console.log("  [PASS] 5. 启动换队后无缝接力续刷原配置组路线");
    }

    // 6. 取消异常触发 interrupted_session.json 现场备份
    {
        const mock = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: true,
                standbyOnComplete: false,
                stages: [
                    { groupName: "第一段", taskKind: "pathing", durationMinutes: 0, routes: ["s1.json"] },
                    { groupName: "第二段", taskKind: "pathing", durationMinutes: 0, routes: ["s2.json"] }
                ]
            })
        }, {
            onRoute: async () => { throw new Error("OperationCanceledException"); }
        });
        await engine.runSchedulerEngine(mock.host);
        assert.ok(mock.fsMem["interrupted_session.json"], "F10 取消有剩余队列时必须写入 interrupted_session.json 备份");
        const backup = JSON.parse(mock.fsMem["interrupted_session.json"]);
        assert.strictEqual(backup.cancelledGroup, "第一段");
        assert.strictEqual(backup.pendingQueue.length, 1);
        passed++;
        console.log("  [PASS] 6. 取消中断自动备份剩余排班现场 interrupted_session.json");
    }

    // 7. Bug-33 修复：件数目标 targetItemCount > 0 净增达标后立刻提前结束本段，不继续跑剩余路线！
    {
        let invQueryIdx = 0;
        const mock = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: true,
                standbyOnComplete: false,
                stages: [
                    {
                        groupName: "慕风蘑菇",
                        taskKind: "pathing",
                        durationMinutes: 0,
                        targetItemName: "慕风蘑菇",
                        targetItemCount: 20,
                        routes: ["m1.json", "m2.json", "m3.json"]
                    }
                ]
            })
        }, {
            onSoloTask: async (task) => {
                if (task.name === "CountInventoryItem") {
                    // 开跑前基准=10；跑完第1条变成 32（净增22 >= 20）！
                    const val = invQueryIdx++ === 0 ? 10 : 32;
                    return { "慕风蘑菇": val };
                }
                return { ok: true };
            }
        });
        await engine.runSchedulerEngine(mock.host);
        assert.deepStrictEqual(mock.executedRoutes, ["m1.json"], "达标后应提前收工，不再跑 m2/m3");
        assert.ok(mock.logs.some(l => l.includes('[HUD_SCHEDULER] TARGET_REACHED GROUP="慕风蘑菇"')), "必须输出 TARGET_REACHED");
        passed++;
        console.log("  [PASS] 7. Bug-33 件数目标净增达标后自动提前收工");
    }

    // 8. Bug-30 修复：AUTO_ENTER_STANDBY 时 returnMainUi 失败绝不谎报 ACCOUNT_READY！
    {
        const mock = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: true,
                standbyOnComplete: false,
                startupAction: { type: "AUTO_ENTER_STANDBY", accountLabel: "朋友" },
                stages: []
            })
        });
        mock.host.genshinApi.returnMainUi = async () => { throw new Error("timeout"); };
        let sleepTicks = 0;
        mock.host.sleepFn = async () => {
            if (++sleepTicks >= 1) throw new Error("OperationCanceledException");
        };
        await engine.runSchedulerEngine(mock.host);
        assert.ok(!mock.logs.some(l => l.includes("ACCOUNT_READY")), "进大世界失败时严禁谎报 ACCOUNT_READY！");
        passed++;
        console.log("  [PASS] 8. Bug-30 免密进大世界失败绝不谎报 ACCOUNT_READY");
    }

    // 9. V2-Bug-02 修复：F10 写入 interrupted_session.json 后，即使主控台/QQ 再次下发同计划刷新了 updatedAt，按 planSignature 依然自动恢复剩余队列并清空现场文件！
    {
        const stages = [
            { groupName: "阶段一", taskKind: "pathing", durationMinutes: 0, routes: ["p1.json"] },
            { groupName: "阶段二", taskKind: "pathing", durationMinutes: 0, routes: ["p2.json"] }
        ];
        const planSig = engine.computePlanSignature(stages);
        const scheduleRun1 = JSON.stringify({
            updatedAt: "2026-11-27 10:00:00",
            planSignature: planSig,
            resumeFromBreakpoint: true,
            standbyOnComplete: false,
            stages
        });
        const mock1 = createMockHost({ "schedule.json": scheduleRun1 }, {
            onRoute: async () => { throw new Error("OperationCanceledException"); }
        });
        await engine.runSchedulerEngine(mock1.host);
        assert.ok(mock1.fsMem["interrupted_session.json"], "取消后必须写入 interrupted_session.json");

        // 模拟用户从主控台再次点「下发并开跑」同份计划：updatedAt 变成了新时间，但 planSignature 相同！
        const scheduleRun2 = JSON.stringify({
            updatedAt: "2026-11-27 10:15:30",
            planSignature: planSig,
            resumeFromBreakpoint: true,
            standbyOnComplete: false,
            stages
        });
        const mock2 = createMockHost({
            "schedule.json": scheduleRun2,
            "interrupted_session.json": mock1.fsMem["interrupted_session.json"]
        });
        await engine.runSchedulerEngine(mock2.host);
        assert.ok(mock2.logs.some(l => l.includes("INTERRUPTED_SESSION_RESTORED")), "同内容排班即使刷新 updatedAt 也必须自动恢复中断现场");
        assert.deepStrictEqual(mock2.executedRoutes, ["p1.json", "p2.json"], "恢复后必须跑完剩余任务");
        assert.deepStrictEqual(JSON.parse(mock2.fsMem["interrupted_session.json"]), {}, "恢复后必须清空 interrupted_session.json 防重复恢复");
        passed++;
        console.log("  [PASS] 9. V2-Bug-02 同计划刷新 updatedAt 重部署后仍按 planSignature 自动恢复并清理");
    }

    // 10. V2-Bug-13 修复：单独 1 条独立任务（队列与插队栈均为空）被 F10 打断也必须落盘且同计划重启自动恢复执行！
    {
        const soloStages = [
            { groupName: "自动秘境", taskKind: "solo", soloTaskName: "AutoDomain", routes: ["[独立]"] }
        ];
        const sig = engine.computePlanSignature(soloStages);
        const sched1 = JSON.stringify({
            updatedAt: "2026-11-27 10:05:00",
            planSignature: sig,
            resumeFromBreakpoint: true,
            standbyOnComplete: false,
            stages: soloStages
        });
        const mock1 = createMockHost({ "schedule.json": sched1 }, {
            onSoloTask: async () => { throw new Error("OperationCanceledException"); }
        });
        await engine.runSchedulerEngine(mock1.host);
        assert.ok(mock1.fsMem["interrupted_session.json"], "单条 Solo 任务被 F10 打断也必须落盘 interrupted_session.json");
        const bk = JSON.parse(mock1.fsMem["interrupted_session.json"]);
        assert.ok(bk.cancelledTask && bk.cancelledTask.taskKind === "solo" && bk.cancelledTask.soloTaskName === "AutoDomain", "cancelledTask 必须完整保存 solo 任务");

        let soloExecuted = 0;
        const sched2 = JSON.stringify({
            updatedAt: "2026-11-27 10:09:00",
            planSignature: sig,
            resumeFromBreakpoint: true,
            standbyOnComplete: false,
            stages: soloStages
        });
        const mock2 = createMockHost({
            "schedule.json": sched2,
            "interrupted_session.json": mock1.fsMem["interrupted_session.json"]
        }, {
            onSoloTask: async (t) => { soloExecuted++; return { ok: true, name: t.name }; }
        });
        await engine.runSchedulerEngine(mock2.host);
        assert.ok(mock2.logs.some(l => l.includes("INTERRUPTED_SESSION_RESTORED")), "单条 Solo 中断现场必须可自动恢复");
        assert.strictEqual(soloExecuted, 1, "恢复后必须精准执行一次该独立任务");
        passed++;
        console.log("  [PASS] 10. V2-Bug-13 单条独立任务 F10 取消自动落盘并支持重启恢复");
    }

    // 11. V2-Bug-06 修复：件数基准盘点失败时严禁拿已有存量充当净增提前收工！
    {
        let callNum = 0;
        const mock = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: true,
                standbyOnComplete: false,
                stages: [
                    { groupName: "慕风蘑菇", taskKind: "pathing", targetItemName: "慕风蘑菇", targetItemCount: 20, routes: ["r1.json", "r2.json"] }
                ]
            })
        }, {
            onSoloTask: async (task) => {
                if (task.name === "CountInventoryItem") {
                    if (callNum++ === 0) throw new Error("背包打开失败");
                    return { "慕风蘑菇": 99 }; // 已有大量旧存量
                }
                return { ok: true };
            }
        });
        await engine.runSchedulerEngine(mock.host);
        assert.deepStrictEqual(mock.executedRoutes, ["r1.json", "r2.json"], "基准失败时绝不能因已有 99 个存量就在 r1 后提前停下！");
        assert.ok(!mock.logs.some(l => l.includes("TARGET_REACHED")), "基准失败时严禁误报 TARGET_REACHED");
        passed++;
        console.log("  [PASS] 11. V2-Bug-06 件数基准盘点失败不退化为绝对存量误判达标");
    }

    // 12. V2-Bug-05 & V2-Bug-14 修复：退门点偏不谎报 GATE_STANDBY；大门进门失败不在门外空跑且能重试成功！
    {
        // 12a: 退门点偏（verifyStillInWorldFn 返回 true）-> 绝不打 GATE_STANDBY，必打 GATE_LOGOUT_FAILED
        const mockLogout = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: true,
                standbyOnComplete: false,
                startupAction: { type: "LOGOUT_TO_GATE" },
                stages: []
            })
        });
        mockLogout.host.verifyStillInWorldFn = async () => true;
        let ticks = 0;
        mockLogout.host.sleepFn = async () => { if (++ticks > 10) throw new Error("OperationCanceledException"); };
        await engine.runSchedulerEngine(mockLogout.host);
        assert.ok(!mockLogout.logs.some(l => l.includes("[HUD_SCHEDULER] GATE_STANDBY")), "点偏仍在世界内时严禁谎报 GATE_STANDBY");
        assert.ok(mockLogout.logs.some(l => l.includes("[HUD_SCHEDULER] GATE_LOGOUT_FAILED")), "点偏时必须输出 GATE_LOGOUT_FAILED");

        // 12b: 大门待命收到 INTERRUPT 时第 1 次进门失败 -> 不得立刻跑图，输出 GATE_ENTER_FAILED，重试进门成功后再跑图！
        let enterAttempts = 0;
        let sleepCount = 0;
        const mockGate = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: true,
                standbyOnComplete: false,
                startupAction: { type: "LOGOUT_TO_GATE" },
                stages: []
            })
        }, {
            onSleep: async (fsMem) => {
                sleepCount++;
                if (sleepCount === 6) {
                    fsMem["command_queue.json"] = JSON.stringify({
                        commands: [{ seq: 201, type: "INTERRUPT", stage: { groupName: "植绒草", taskKind: "pathing", routes: ["g1.json"] } }]
                    });
                }
                if (sleepCount >= 120) {
                    throw new Error("OperationCanceledException");
                }
            }
        });
        mockGate.host.verifyStillInWorldFn = async () => false;
        let inWorld = true; // 退门前在大世界，退门后在门外；第 1 次进门尝试全部失败，第 2 次重试才进大世界！
        let returnMainUiCalls = 0;
        mockGate.host.genshinApi.returnMainUi = async () => {
            returnMainUiCalls++;
            if (returnMainUiCalls === 1) return true; // logoutToGateSafe 前置校验通过
            enterAttempts++;
            if (enterAttempts <= 11) throw new Error("still at gate"); // 第 1 轮 enterFromGateSafe (1+10次) 全部失败
            return true; // 第 2 轮自动重试进门成功！
        };
        await engine.runSchedulerEngine(mockGate.host);
        assert.ok(mockGate.logs.some(l => l.includes("GATE_ENTER_FAILED")), "首次进门失败必须打 GATE_ENTER_FAILED 且不能在门外空跑");
        assert.deepStrictEqual(mockGate.executedRoutes, ["g1.json"], "自动重试进门成功后必须顺利跑完队列任务");

        // 12c: V2-Bug-05 生产默认 OCR 退门校验（不注入 verifyStillInWorldFn，仅提供 captureGameRegion + RecognitionObject.Ocr）：
        // 若点偏后屏幕右下角仍识别到 UID，生产默认校验必须拦截并打 GATE_LOGOUT_FAILED，绝不谎报 GATE_STANDBY！
        const clickedPts = [];
        const mockOcrStillInWorld = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: true,
                standbyOnComplete: false,
                startupAction: { type: "LOGOUT_TO_GATE" },
                stages: []
            })
        });
        mockOcrStillInWorld.host.clickFn = (x, y) => clickedPts.push([x, y]);
        mockOcrStillInWorld.host.recognitionObjectApi = { Ocr: (x, y, w, h) => ({ x, y, w, h }) };
        mockOcrStillInWorld.host.captureGameRegionFn = () => ({
            findMulti(ro) {
                if (ro.x === 640 && ro.y === 320) return Object.assign([{ text: "退出登录", x: 910, y: 470, width: 100, height: 30, isExist: () => true }], { count: 1 });
                if (ro.x === 760 && ro.y === 620) return Object.assign([{ text: "确认", x: 1120, y: 740, width: 80, height: 30, isExist: () => true }], { count: 1 });
                if (ro.x === 1480 && ro.y === 1015) return Object.assign([{ text: "UID: 100000001", x: 1600, y: 1030, width: 200, height: 30, isExist: () => true }], { count: 1 });
                return Object.assign([], { count: 0 });
            },
            dispose() {}
        });
        let ocrTicks = 0;
        mockOcrStillInWorld.host.sleepFn = async () => { if (++ocrTicks > 10) throw new Error("OperationCanceledException"); };
        await engine.runSchedulerEngine(mockOcrStillInWorld.host);
        assert.ok(clickedPts.some(p => p[0] === 960 && p[1] === 485), "OCR 必须点击「退出登录」文字中心坐标");
        assert.ok(clickedPts.some(p => p[0] === 1160 && p[1] === 755), "OCR 必须点击「确认」文字中心坐标");
        assert.ok(!mockOcrStillInWorld.logs.some(l => l.includes("[HUD_SCHEDULER] GATE_STANDBY")), "生产默认 OCR 检出仍在大世界时严禁谎报 GATE_STANDBY");
        assert.ok(mockOcrStillInWorld.logs.some(l => l.includes("[HUD_SCHEDULER] GATE_LOGOUT_FAILED")), "生产默认 OCR 检出点偏必须打 GATE_LOGOUT_FAILED");
        passed++;
        console.log("  [PASS] 12. V2-Bug-05/14 退门 OCR 点击 + 生产默认防点偏校验 + 大门进门重试");
    }

    // 13. 变更排班内容后 planSignature 改变 -> 旧 interrupted_session.json 自动清空绝不诈尸！
    {
        const oldStages = [{ groupName: "旧任务", taskKind: "pathing", routes: ["old1.json"] }];
        const newStages = [{ groupName: "全新任务", taskKind: "pathing", routes: ["new1.json"] }];
        const oldSig = engine.computePlanSignature(oldStages);
        const newSig = engine.computePlanSignature(newStages);
        assert.notStrictEqual(oldSig, newSig, "不同排班内容必须产生不同 planSignature");
        const mock = createMockHost({
            "schedule.json": JSON.stringify({ updatedAt: "2026-11-27 11:00:00", planSignature: newSig, resumeFromBreakpoint: true, standbyOnComplete: false, stages: newStages }),
            "interrupted_session.json": JSON.stringify({
                savedAtMs: Date.now(),
                planSignature: oldSig,
                cancelledTask: { groupName: "旧任务", taskKind: "pathing", routes: ["old1.json"], nextIdx: 0 },
                interruptStack: [],
                pendingQueue: []
            })
        });
        await engine.runSchedulerEngine(mock.host);
        assert.ok(!mock.logs.some(l => l.includes("INTERRUPTED_SESSION_RESTORED")), "更换全新排班后绝不可恢复旧任务现场");
        assert.deepStrictEqual(mock.executedRoutes, ["new1.json"], "必须只执行新排班任务");
        assert.deepStrictEqual(JSON.parse(mock.fsMem["interrupted_session.json"]), {}, "过时现场必须被自动清空");
        passed++;
        console.log("  [PASS] 13. 排班内容变更后 planSignature 变化自动清空旧现场绝不诈尸");
    }

    // 14. V8 草神扫码背包净增自动校准：开跑前采基准 + 每 N 条与收尾输出 BAG_SYNC 真实净增，且与件数目标复用基准不重复开包
    {
        // 14a: 3 条路线 + bagSyncInterval=2 -> 开跑前(50) + 第2条后(58, GAINED=8) + 收尾(63, GAINED=13) 共开包 3 次
        let bagVal = 50;
        let bagReadCalls = 0;
        const mockSync = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: true,
                standbyOnComplete: false,
                stages: [{
                    groupName: "琉璃袋",
                    taskKind: "pathing",
                    bagSyncItemName: "琉璃袋",
                    bagSyncInterval: 2,
                    routes: ["r1.json", "r2.json", "r3.json"]
                }]
            })
        }, {
            onRoute: (rel) => {
                if (rel === "r1.json") bagVal += 3;
                if (rel === "r2.json") bagVal += 5;
                if (rel === "r3.json") bagVal += 5;
            },
            onSoloTask: (t) => {
                if (t.name === "CountInventoryItem") {
                    bagReadCalls++;
                    return { "琉璃袋": bagVal };
                }
                return { ok: true };
            }
        });
        await engine.runSchedulerEngine(mockSync.host);
        assert.strictEqual(bagReadCalls, 3, "3条路线+每2条同步应精确开包3次（基准+第2条+收尾）");
        assert.ok(mockSync.logs.some(l => l.includes('[HUD_SCHEDULER] BAG_BASELINE ITEM="琉璃袋" COUNT=50')), "必须记录开跑前背包基准");
        assert.ok(mockSync.logs.some(l => l.includes('[HUD_SCHEDULER] BAG_SYNC ITEM="琉璃袋" BEFORE=50 AFTER=58 GAINED=8')), "第2条后必须输出阶段中盘点净增8");
        assert.ok(mockSync.logs.some(l => l.includes('[HUD_SCHEDULER] BAG_SYNC ITEM="琉璃袋" BEFORE=50 AFTER=63 GAINED=13')), "阶段收尾必须输出最终真实净增13");

        // 14b: 同时设置 targetItemCount=5 与 bagSyncItemName="琉璃袋" -> 复用同一基准，绝不重复开包，达标瞬间同时输出 BAG_SYNC 与 TARGET_REACHED
        let bagVal2 = 100;
        let bagReadCalls2 = 0;
        const mockCombo = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: true,
                standbyOnComplete: false,
                stages: [{
                    groupName: "琉璃袋",
                    taskKind: "pathing",
                    targetItemName: "琉璃袋",
                    targetItemCount: 5,
                    bagSyncItemName: "琉璃袋",
                    bagSyncInterval: 5,
                    routes: ["c1.json", "c2.json"]
                }]
            })
        }, {
            onRoute: () => { bagVal2 += 6; },
            onSoloTask: (t) => {
                if (t.name === "CountInventoryItem") {
                    bagReadCalls2++;
                    return { "琉璃袋": bagVal2 };
                }
                return { ok: true };
            }
        });
        await engine.runSchedulerEngine(mockCombo.host);
        assert.strictEqual(bagReadCalls2, 2, "件数目标与草神补录并存时应复用基准（1次基准+1次达标检查=2次），绝不重复开包");
        assert.deepStrictEqual(mockCombo.executedRoutes, ["c1.json"], "达标后应提前收工不跑第2条");
        assert.ok(mockCombo.logs.some(l => l.includes('[HUD_SCHEDULER] BAG_SYNC ITEM="琉璃袋" BEFORE=100 AFTER=106 GAINED=6')));
        assert.ok(mockCombo.logs.some(l => l.includes('[HUD_SCHEDULER] TARGET_REACHED')));

        // 14c: 换队必须明确输出 PARTY_SWITCHED 回执（OK=1）
        const mockParty = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: true,
                standbyOnComplete: false,
                stages: [{ groupName: "水晶块", taskKind: "pathing", partyName: "挖矿队", routes: ["ore1.json"] }]
            })
        });
        await engine.runSchedulerEngine(mockParty.host);
        assert.ok(mockParty.logs.some(l => l.includes('[HUD_SCHEDULER] PARTY_SWITCHED NAME="挖矿队" OK=1')), "自动换队必须输出明确成功回执");
        passed++;
        console.log("  [PASS] 14. V8 草神扫码背包净增校准（阶段中+收尾精准同步，并与件数目标复用基准零重复开包）+ 换队回执");
    }

    // 15. 换队首尾标点清洗（「，妮露绽放队」->「妮露绽放队」）+ OCR 尾字误差容错正则重试
    {
        const mockClean = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: true,
                standbyOnComplete: false,
                stages: [{ groupName: "异种合成魔兽", taskKind: "pathing", partyName: "，妮露绽放队！", routes: ["m1.json"] }]
            })
        }, {
            onSwitchParty: (name) => name === ".*妮露绽放.*" // 模拟精确名因游戏 OCR 多出尾字未命中，但容错正则命中！
        });
        await engine.runSchedulerEngine(mockClean.host);
        assert.deepStrictEqual(mockClean.switchedParties, ["妮露绽放队", ".*妮露绽放.*"]);
        assert.ok(mockClean.logs.some(l => l.includes('[HUD_SCHEDULER] PARTY_SWITCHED NAME="妮露绽放队" OK=1')));
        passed++;
        console.log("  [PASS] 15. 换队首尾标点清洗与 OCR 容错正则自动重试成功");
    }

    // 16. V9 全能力引擎：参数化秘境(防烧脆弱树脂+掉落回执) / 地脉花(好感队) / 首领BOSS / 领取历练点 + 低版本优雅降级
    {
        assert.strictEqual(engine.ENGINE_VERSION, 9, "引擎版本必须为 V9");
        let capturedDomainParam = null;
        let capturedLeyParam = null;
        let capturedBossParam = null;
        let claimedDaily = 0;

        const mockV9 = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: false,
                standbyOnComplete: false,
                stages: [
                    { groupName: "虹灵的净土", taskKind: "auto_domain", domainName: "虹灵的净土", roundCount: 4, partyName: "雷九万班", allowFragileResin: false },
                    { groupName: "地脉·藏金之花", taskKind: "auto_leyline", leyLineType: "藏金之花", leyLineCountry: "璃月", roundCount: 0, partyName: "妮露绽放队", friendshipPartyName: "好感队", allowFragileResin: false },
                    { groupName: "水形幻人", taskKind: "auto_boss", bossName: "水形幻人", roundCount: 2, partyName: "仆人队", allowFragileResin: false },
                    { groupName: "领取历练点奖励", taskKind: "claim_daily" }
                ]
            })
        });
        mockV9.host.createAutoDomainParam = (n) => ({ RoundNum: n, UseFragileResin: true });
        mockV9.host.createAutoLeyLineParam = (c, country, t) => ({ count: c, country, leyLineType: t, useFragileResin: true });
        mockV9.host.createAutoBossParam = () => ({ useFragileResin: true });
        mockV9.host.dispatcherApi.runAutoDomainTask = async (p) => { capturedDomainParam = p; return { "黑曜秘典之羽": 2 }; };
        mockV9.host.dispatcherApi.runAutoLeyLineOutcropTask = async (p) => { capturedLeyParam = p; return { "摩拉": 60000 }; };
        mockV9.host.dispatcherApi.runAutoBossTask = async (p) => { capturedBossParam = p; return { "未能达成超越之水": 3 }; };
        mockV9.host.genshinApi.claimEncounterPointsRewards = async () => { claimedDaily++; };

        await engine.runSchedulerEngine(mockV9.host);
        assert.strictEqual(capturedDomainParam.DomainName, "虹灵的净土");
        assert.strictEqual(capturedDomainParam.PartyName, "雷九万班");
        assert.strictEqual(capturedDomainParam.UseFragileResin, false, "秘境必须严守脆弱树脂保护红线");
        assert.strictEqual(capturedLeyParam.country, "璃月");
        assert.strictEqual(capturedLeyParam.friendshipTeam, "好感队");
        assert.strictEqual(capturedLeyParam.isResinExhaustionMode, true, "roundCount=0 应开启清体力模式");
        assert.strictEqual(capturedLeyParam.useFragileResin, false, "地脉必须严守脆弱树脂保护红线");
        assert.strictEqual(capturedBossParam.bossName, "水形幻人");
        assert.strictEqual(capturedBossParam.runCount, 2);
        assert.strictEqual(claimedDaily, 1, "应调用 claimEncounterPointsRewards");
        assert.ok(mockV9.logs.some(l => l.includes('[HUD_SCHEDULER] TASK_REWARDS KIND="domain"') && l.includes('"黑曜秘典之羽":2')), "必须输出秘境掉落回执");
        assert.ok(mockV9.logs.some(l => l.includes('[HUD_SCHEDULER] TASK_REWARDS KIND="boss"') && l.includes('"未能达成超越之水":3')), "必须输出首领掉落回执");

        // 低版本 BetterGI 无 createAutoDomainParam 时必须优雅降级至 SoloTask("AutoDomain") 不崩溃！
        let fallbackSolo = "";
        const mockLegacy = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: false,
                standbyOnComplete: false,
                stages: [{ groupName: "虹灵的净土", taskKind: "auto_domain", domainName: "虹灵的净土", roundCount: 2 }]
            })
        }, {
            onSoloTask: (t) => { fallbackSolo = t.name; return { ok: true }; }
        });
        await engine.runSchedulerEngine(mockLegacy.host);
        assert.strictEqual(fallbackSolo, "AutoDomain", "低版本 BGI 必须优雅降级至原生 AutoDomain");
        passed++;
        console.log("  [PASS] 16. V9 参数化秘境/地脉/首领/历练点 + 脆弱树脂红线 + 掉落回执 + 低版本优雅降级全通过");
    }

    console.log(`\n🎉 Node.js 调度引擎测试全部通过：${passed}/${passed} PASS`);
}

runAllTests().catch(err => {
    console.error("❌ 测试失败:", err);
    process.exit(1);
});
