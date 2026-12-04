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
    assert.strictEqual(engine.ENGINE_VERSION, 11, "ENGINE_VERSION 必须为 11");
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

    // 16. V11 全能力引擎：参数化秘境(防烧脆弱树脂+掉落回执) / 地脉花(好感队) / 首领BOSS / 领取历练点 + 显式允许才降级
    {
        assert.strictEqual(engine.ENGINE_VERSION, 11, "引擎版本必须为 V11");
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

        // 低版本 BetterGI 无 createAutoDomainParam 时，仅当显式开启 allowGenericDomainFallback=true 才降级至通用 AutoDomain！
        let fallbackSolo = "";
        const mockLegacy = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: false,
                standbyOnComplete: false,
                stages: [{ groupName: "虹灵的净土", taskKind: "auto_domain", domainName: "虹灵的净土", roundCount: 2, allowGenericDomainFallback: true }]
            })
        }, {
            onSoloTask: (t) => { fallbackSolo = t.name; return { ok: true }; }
        });
        await engine.runSchedulerEngine(mockLegacy.host);
        assert.strictEqual(fallbackSolo, "AutoDomain", "显式允许回退时，低版本 BGI 可降级至原生 AutoDomain");
        passed++;
        console.log("  [PASS] 16. V11 参数化秘境/地脉/首领/历练点 + 脆弱树脂红线 + 掉落回执 + 显式降级全通过");
    }

    // 17. A03 回归：多阶段 INTERRUPT（如插队养武器/角色 2 个阶段）必须完整保序执行后再恢复原任务断点！
    {
        let injectedInterrupt = false;
        const mockMultiInt = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: false,
                standbyOnComplete: false,
                stages: [
                    { stageId: "st_orig", groupName: "原任务A", taskKind: "pathing", routes: ["a1.json", "a2.json"] }
                ]
            })
        }, {
            onRoute: (filePath, fsMem) => {
                if (!injectedInterrupt && filePath.endsWith("a1.json")) {
                    injectedInterrupt = true;
                    fsMem["command_queue.json"] = JSON.stringify({
                        queueGeneration: "gen_int_17",
                        latestSeq: 1,
                        commands: [{
                            seq: 1,
                            type: "INTERRUPT",
                            stages: [
                                { stageId: "st_int_1", groupName: "插队阶段1", taskKind: "pathing", routes: ["i1.json"] },
                                { stageId: "st_int_2", groupName: "插队阶段2", taskKind: "pathing", routes: ["i2.json"] }
                            ]
                        }]
                    });
                }
            }
        });
        await engine.runSchedulerEngine(mockMultiInt.host);
        assert.deepStrictEqual(
            mockMultiInt.executedRoutes,
            ["a1.json", "i1.json", "i2.json", "a2.json"],
            "多阶段插队必须完整保序执行 i1 -> i2 后再恢复原任务 a2，绝不可丢弃第 2 阶段！"
        );
        passed++;
        console.log("  [PASS] 17. A03 多阶段 INTERRUPT 保序执行并完整恢复原任务断点");
    }

    // 18. A07 回归：REMOVE_QUEUE_AT 优先按稳定 stageId 删除；当 stageId 已出队不存在时绝不退回旧索引误删下一项！
    {
        let sentRemoves = false;
        const mockRemove = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: false,
                standbyOnComplete: false,
                stages: [
                    { stageId: "st_0", groupName: "当前项", taskKind: "pathing", routes: ["r0.json"] },
                    { stageId: "st_keep", groupName: "保留项", taskKind: "pathing", routes: ["r_keep.json"] },
                    { stageId: "st_del", groupName: "待删项", taskKind: "pathing", routes: ["r_del.json"] }
                ]
            })
        }, {
            onRoute: (filePath, fsMem) => {
                if (!sentRemoves && filePath.endsWith("r0.json")) {
                    sentRemoves = true;
                    fsMem["command_queue.json"] = JSON.stringify({
                        queueGeneration: "gen_rm_18",
                        latestSeq: 2,
                        commands: [
                            // 故意把 index 指向 0（保留项），但 stageId 指向 st_del -> 必须按 stageId 精准删 st_del，保留 st_keep！
                            { seq: 1, type: "REMOVE_QUEUE_AT", index: 0, stageId: "st_del" },
                            // 再次删除一个已不存在的 stageId，且 index=0 -> 必须拒绝且绝不可退回 index=0 误删 st_keep！
                            { seq: 2, type: "REMOVE_QUEUE_AT", index: 0, stageId: "st_ghost_already_started" }
                        ]
                    });
                }
            }
        });
        await engine.runSchedulerEngine(mockRemove.host);
        assert.deepStrictEqual(
            mockRemove.executedRoutes,
            ["r0.json", "r_keep.json"],
            "按 stageId 精准删除后，陈旧 stageId 绝不可按旧 index 误删保留项！"
        );
        const rt18 = JSON.parse(mockRemove.fsMem["runtime_state.json"]);
        const ack1 = (rt18.recentCommandAcks || []).find(a => a.seq === 1);
        const ack2 = (rt18.recentCommandAcks || []).find(a => a.seq === 2);
        assert.strictEqual(ack1?.status, "applied", "命中 stageId 的删除应写入 applied ACK");
        assert.strictEqual(ack2?.status, "noop", "不存在 stageId 的删除应写入 noop ACK 且绝不误删");
        passed++;
        console.log("  [PASS] 18. A07 按稳定 stageId 精准删排队且过时 stageId 绝不误删 + ACK 回执");
    }

    // 19. A11 回归：gate_standby 状态下统一处理队列命令（CLEAR_QUEUE 生效，不支持的 SWITCH_PARTY 写入 rejected ACK）
    {
        let ticks = 0;
        const mockGate = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: false,
                standbyOnComplete: true,
                startupAction: { type: "LOGOUT_TO_GATE" },
                stages: [
                    { stageId: "st_g1", groupName: "定时项1", taskKind: "pathing", routes: ["g1.json"] },
                    { stageId: "st_g2", groupName: "定时项2", taskKind: "pathing", routes: ["g2.json"] }
                ]
            })
        }, {
            onSleep: (fsMem) => {
                ticks++;
                if (ticks === 6) {
                    fsMem["command_queue.json"] = JSON.stringify({
                        queueGeneration: "gen_gate_19",
                        latestSeq: 2,
                        commands: [
                            { seq: 1, type: "CLEAR_QUEUE" },
                            { seq: 2, type: "SWITCH_PARTY", partyName: "钟离队" }
                        ]
                    });
                } else if (ticks >= 12) {
                    throw new Error("OperationCanceledException");
                }
            }
        });
        mockGate.host.verifyStillInWorldFn = async () => false;
        await engine.runSchedulerEngine(mockGate.host);
        const rt19 = JSON.parse(mockGate.fsMem["runtime_state.json"]);
        assert.strictEqual((rt19.queuedGroups || []).length, 0, "gate_standby 下 CLEAR_QUEUE 必须真实清空后续排队");
        assert.ok((rt19.recentCommandAcks || []).some(a => a.seq === 1 && a.status === "applied"), "CLEAR_QUEUE 应写入 applied ACK");
        assert.ok((rt19.recentCommandAcks || []).some(a => a.seq === 2 && a.status === "rejected"), "gate_standby 下 SWITCH_PARTY 必须写入 rejected ACK");
        passed++;
        console.log("  [PASS] 19. A11 gate_standby 三态统一命令处理与 applied/rejected ACK 闭环");
    }

    // 20. A09 回归：BetterGI 0.67.0 claimEncounterPointsRewards() 返回 false 时绝不可误判为成功！
    {
        const mockClaimFail = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: false,
                standbyOnComplete: false,
                stages: [{ stageId: "st_cd", groupName: "领取历练点奖励", taskKind: "claim_daily" }]
            })
        });
        mockClaimFail.host.genshinApi.claimEncounterPointsRewards = async () => false;
        await engine.runSchedulerEngine(mockClaimFail.host);
        assert.ok(
            mockClaimFail.logs.some(l => l.includes('SOLO_DONE') && l.includes('失败')),
            "claimEncounterPointsRewards 返回 false 时必须输出失败状态"
        );
        assert.ok(
            !mockClaimFail.logs.some(l => l.includes('历练点奖励已领取')),
            "claimEncounterPointsRewards 返回 false 时绝不可输出假成功！"
        );
        passed++;
        console.log("  [PASS] 20. A09 BetterGI 0.67.0 历练点返回 false 严判失败不报假完成");
    }

    // 21. A05 回归：computePlanSignature 纳入完整路线列表、周日序号、脆弱树脂开关与账号归属
    {
        const base = {
            ownerAccountKey: "uid:100000001",
            stages: [{
                taskKind: "pathing",
                groupName: "测试",
                routes: ["a.json", "b.json", "c.json"],
                sundaySelectedValue: "1",
                allowFragileResin: false
            }]
        };
        const midRouteChanged = JSON.parse(JSON.stringify(base));
        midRouteChanged.stages[0].routes[1] = "b_changed.json";

        const sundayChanged = JSON.parse(JSON.stringify(base));
        sundayChanged.stages[0].sundaySelectedValue = "2";

        const accountChanged = JSON.parse(JSON.stringify(base));
        accountChanged.ownerAccountKey = "uid:200000002";

        const sigBase = engine.computePlanSignature(base.stages, base.ownerAccountKey);
        assert.ok(sigBase.length === 16, "计划签名应为 16 位十六进制哈希");
        assert.notStrictEqual(sigBase, engine.computePlanSignature(midRouteChanged.stages, midRouteChanged.ownerAccountKey), "中间路线变化时计划签名必须变化");
        assert.notStrictEqual(sigBase, engine.computePlanSignature(sundayChanged.stages, sundayChanged.ownerAccountKey), "周日序号变化时计划签名必须变化");
        assert.notStrictEqual(sigBase, engine.computePlanSignature(accountChanged.stages, accountChanged.ownerAccountKey), "账号归属变化时计划签名必须变化");
        passed++;
        console.log("  [PASS] 21. A05 computePlanSignature 覆盖全路线、周日序号与账号归属");
    }

    // 22. 实验① 验收：目标「再采 5 个」跑完全部路线只净增 2 个 -> 必须产出 partial(2/5)，绝不误报目标达成！
    {
        let invReads = 0;
        const mockPartial = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: false,
                standbyOnComplete: false,
                stages: [{
                    operationId: "op_exp1",
                    stageId: "st_exp1",
                    groupName: "植绒草",
                    taskKind: "pathing",
                    targetItemName: "植绒草",
                    targetItemCount: 5,
                    goalMode: "delta",
                    routes: ["p1.json", "p2.json"]
                }]
            })
        }, {
            onSoloTask: (t) => {
                if (t.name === "CountInventoryItem") {
                    invReads++;
                    return invReads === 1 ? { "植绒草": 10 } : { "植绒草": 12 }; // 净增 2 < 5
                }
                return { ok: true };
            }
        });
        await engine.runSchedulerEngine(mockPartial.host);
        const rt22 = JSON.parse(mockPartial.fsMem["runtime_state.json"]);
        const gr22 = (rt22.recentGoalResults || []).find(g => g.operationId === "op_exp1");
        assert.ok(gr22, "必须写入 recentGoalResults");
        assert.strictEqual(gr22.status, "partial", "路线跑完仅净增 2/5 时必须标记为 partial");
        assert.strictEqual(gr22.baselineCount, 10);
        assert.strictEqual(gr22.finalCount, 12);
        assert.strictEqual(gr22.gainedCount, 2);
        assert.strictEqual(gr22.goalCount, 5);
        assert.strictEqual(gr22.reason, "routes_exhausted_short_of_goal");
        passed++;
        console.log("  [PASS] 22. 实验① 路线跑完仅净增 2/5 -> 准确判定 partial 并保留还差 3 个证据");
    }

    // 23. 实验② 验收：目标「再采 5 个」实际净增 5 个 -> achieved + 提前停；以及「背包凑到 15 个(stock)」达标判定
    {
        let invReads = 0;
        const mockAchieved = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: false,
                standbyOnComplete: false,
                stages: [
                    {
                        operationId: "op_exp2_delta",
                        stageId: "st_exp2_delta",
                        groupName: "慕风蘑菇",
                        taskKind: "pathing",
                        targetItemName: "慕风蘑菇",
                        targetItemCount: 5,
                        goalMode: "delta",
                        routes: ["m1.json", "m2.json", "m3.json"]
                    },
                    {
                        operationId: "op_exp2_stock",
                        stageId: "st_exp2_stock",
                        groupName: "风车菊",
                        taskKind: "pathing",
                        targetItemName: "风车菊",
                        targetItemCount: 15,
                        goalMode: "stock",
                        routes: ["w1.json", "w2.json"]
                    }
                ]
            })
        }, {
            onSoloTask: (t) => {
                if (t.name === "CountInventoryItem") {
                    invReads++;
                    const item = (t.args && t.args.itemNames && t.args.itemNames[0]) || "";
                    if (item === "慕风蘑菇") return invReads === 1 ? { "慕风蘑菇": 10 } : { "慕风蘑菇": 15 };
                    if (item === "风车菊") return invReads <= 3 ? { "风车菊": 13 } : { "风车菊": 15 };
                }
                return { ok: true };
            }
        });
        await engine.runSchedulerEngine(mockAchieved.host);
        const rt23 = JSON.parse(mockAchieved.fsMem["runtime_state.json"]);
        const grDelta = (rt23.recentGoalResults || []).find(g => g.operationId === "op_exp2_delta");
        const grStock = (rt23.recentGoalResults || []).find(g => g.operationId === "op_exp2_stock");
        assert.strictEqual(grDelta?.status, "achieved");
        assert.strictEqual(grDelta?.gainedCount, 5);
        assert.strictEqual(grStock?.status, "achieved");
        assert.strictEqual(grStock?.finalCount, 15);
        passed++;
        console.log("  [PASS] 23. 实验② delta(再采 5 个) 与 stock(背包凑到 15 个) 双模式准确判定 achieved");
    }

    // 24. 实验③ 验收：目标「再采 5 个」但背包读取返回空对象 {} -> 必须判定 unverified，绝不伪造完成！
    {
        const mockUnverified = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: false,
                standbyOnComplete: false,
                stages: [{
                    operationId: "op_exp3",
                    stageId: "st_exp3",
                    groupName: "石珀",
                    taskKind: "pathing",
                    targetItemName: "石珀",
                    targetItemCount: 5,
                    goalMode: "delta",
                    routes: ["c1.json"]
                }]
            })
        }, {
            onSoloTask: (t) => t.name === "CountInventoryItem" ? {} : { ok: true }
        });
        await engine.runSchedulerEngine(mockUnverified.host);
        const rt24 = JSON.parse(mockUnverified.fsMem["runtime_state.json"]);
        const gr24 = (rt24.recentGoalResults || []).find(g => g.operationId === "op_exp3");
        assert.strictEqual(gr24?.status, "unverified", "背包返回空对象时必须标为 unverified");
        assert.strictEqual(gr24?.reason, "INVENTORY_UNAVAILABLE");
        passed++;
        console.log("  [PASS] 24. 实验③ 背包读取失败返回空对象 -> 准确标为 unverified（绝不误判完成）");
    }

    // 25. 实验④ 验收：指定秘境 4 次且宿主缺少 createAutoDomainParam -> 默认严守树脂红线拦截，0 次调用通用 AutoDomain！
    {
        let soloDomainCalls = 0;
        const mockDomainGuard = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: false,
                standbyOnComplete: false,
                stages: [{
                    operationId: "op_exp4",
                    stageId: "st_exp4",
                    groupName: "塞西莉亚苗圃",
                    taskKind: "auto_domain",
                    domainName: "塞西莉亚苗圃",
                    roundCount: 4,
                    requireExactDomain: true,
                    allowGenericDomainFallback: false
                }]
            })
        }, {
            onSoloTask: (t) => { if (t.name === "AutoDomain") soloDomainCalls++; return { ok: true }; }
        });
        await engine.runSchedulerEngine(mockDomainGuard.host);
        assert.strictEqual(soloDomainCalls, 0, "缺少指定秘境参数接口时绝不可擅自回退通用 AutoDomain 烧错树脂！");
        const rt25 = JSON.parse(mockDomainGuard.fsMem["runtime_state.json"]);
        const gr25 = (rt25.recentGoalResults || []).find(g => g.operationId === "op_exp4");
        assert.strictEqual(gr25?.status, "failed");
        assert.strictEqual(gr25?.reason, "HOST_LACKS_PARAM_DOMAIN");
        passed++;
        console.log("  [PASS] 25. 实验④ 宿主缺指定秘境接口 -> 零消耗树脂保护拦截并写入 HOST_LACKS_PARAM_DOMAIN");
    }

    // 26. 实验⑤ + 实机 Bug #5 验收：换队失败时命令 ACK 必须写 failed，且启动换队失败绝不输出 STANDBY REASON="PARTY_SWITCHED"！
    {
        let ticks26 = 0;
        const mockSwFail = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: false,
                standbyOnComplete: true,
                startupAction: { type: "SWITCH_PARTY", partyName: "不存在的队", operationId: "op_start_fail" },
                stages: []
            })
        }, {
            onSwitchParty: () => false,
            onSleep: (fsMem) => {
                ticks26++;
                if (ticks26 === 2) {
                    fsMem["command_queue.json"] = JSON.stringify({
                        queueGeneration: "gen_exp5",
                        latestSeq: 1,
                        commands: [{ seq: 1, type: "SWITCH_PARTY", partyName: "错队名", operationId: "op_hot_fail" }]
                    });
                } else if (ticks26 >= 6) {
                    throw new Error("OperationCanceledException");
                }
            }
        });
        await engine.runSchedulerEngine(mockSwFail.host);
        assert.ok(mockSwFail.logs.some(l => l.includes('STANDBY') && l.includes('REASON="PARTY_SWITCH_FAILED"')), "启动换队失败必须写 PARTY_SWITCH_FAILED");
        assert.ok(!mockSwFail.logs.some(l => l.includes('STANDBY') && l.includes('REASON="PARTY_SWITCHED"')), "启动换队失败绝不可写假成功 PARTY_SWITCHED");
        const rt26 = JSON.parse(mockSwFail.fsMem["runtime_state.json"]);
        const ack26 = (rt26.recentCommandAcks || []).find(a => a.seq === 1);
        assert.strictEqual(ack26?.status, "failed", "热换队失败时 recentCommandAcks 必须严格写 status=failed，绝不能写 applied！");
        passed++;
        console.log("  [PASS] 26. 实验⑤ + 实机 Bug #5 换队失败真实写 failed ACK 与 PARTY_SWITCH_FAILED");
    }

    // 27. 实机 Bug #3 验收：同批次积压多条 SWITCH_PARTY 自动去重合并 + 运行中热换队先传七天神像安全点再切队！
    {
        let injectedMultiSw = false;
        let statueTpCount = 0;
        const mockBurstSw = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: false,
                standbyOnComplete: false,
                stages: [{ stageId: "st_burst", groupName: "丘丘人", taskKind: "pathing", routes: ["h1.json", "h2.json"] }]
            })
        }, {
            onRoute: (rel, fsMem) => {
                if (!injectedMultiSw && rel.endsWith("h1.json")) {
                    injectedMultiSw = true;
                    fsMem["command_queue.json"] = JSON.stringify({
                        queueGeneration: "gen_burst",
                        latestSeq: 3,
                        commands: [
                            { seq: 1, type: "SWITCH_PARTY", partyName: "永动队", operationId: "op_sw1" },
                            { seq: 2, type: "SWITCH_PARTY", partyName: "永冻队", operationId: "op_sw2" },
                            { seq: 3, type: "SWITCH_PARTY", partyName: "永冻队", operationId: "op_sw3" }
                        ]
                    });
                }
            }
        });
        mockBurstSw.host.genshinApi.tpToStatueOfTheSeven = async () => { statueTpCount++; return true; };
        await engine.runSchedulerEngine(mockBurstSw.host);
        assert.deepStrictEqual(mockBurstSw.switchedParties, ["永冻队"], "积压的 3 条换队必须合并去重，仅执行最后一条！");
        assert.ok(statueTpCount >= 1, "运行中热换队必须先传送七天神像安全点再切队！");
        const rt27 = JSON.parse(mockBurstSw.fsMem["runtime_state.json"]);
        const ack1 = (rt27.recentCommandAcks || []).find(a => a.seq === 1);
        const ack2 = (rt27.recentCommandAcks || []).find(a => a.seq === 2);
        const ack3 = (rt27.recentCommandAcks || []).find(a => a.seq === 3);
        assert.strictEqual(ack1?.status, "superseded");
        assert.strictEqual(ack2?.status, "superseded");
        assert.strictEqual(ack3?.status, "applied");
        passed++;
        console.log("  [PASS] 27. 实机 Bug #3 积压换队合并去重(superseded) + 运行中热换队先传七天神像安全点");
    }

    // 28. P1 中途改单（待运行队列项）：按 stageId 原地把第 2 项从 5 个改为 2 个，第 1 项保持 5 个不变，不存在的 stageId 写 noop ACK！
    {
        let injectedModQ = false;
        let invCounts = { "慕风蘑菇": 10, "风车菊": 20 };
        const mockModQueued = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: false,
                standbyOnComplete: false,
                stages: [
                    {
                        operationId: "op_modq",
                        stageId: "st_q1",
                        groupName: "慕风蘑菇",
                        taskKind: "pathing",
                        targetItemName: "慕风蘑菇",
                        targetItemCount: 5,
                        goalMode: "delta",
                        routes: ["m1.json", "m2.json"]
                    },
                    {
                        operationId: "op_modq",
                        stageId: "st_q2",
                        groupName: "风车菊",
                        taskKind: "pathing",
                        targetItemName: "风车菊",
                        targetItemCount: 5,
                        goalMode: "delta",
                        routes: ["w1.json", "w2.json", "w3.json"]
                    }
                ]
            })
        }, {
            onRoute: (rel, fsMem) => {
                if (rel.endsWith("m1.json")) {
                    invCounts["慕风蘑菇"] += 3;
                    if (!injectedModQ) {
                        injectedModQ = true;
                        fsMem["command_queue.json"] = JSON.stringify({
                            queueGeneration: "gen_modq",
                            latestSeq: 2,
                            commands: [
                                { seq: 1, type: "UPDATE_QUEUED_STAGE", stageId: "st_q2", targetItemCount: 2, goalMode: "delta", operationId: "op_modq" },
                                { seq: 2, type: "UPDATE_QUEUED_STAGE", stageId: "st_missing", targetItemCount: 1, operationId: "op_modq" }
                            ]
                        });
                    }
                } else if (rel.endsWith("m2.json")) {
                    invCounts["慕风蘑菇"] += 2;
                } else if (rel.endsWith("w1.json")) {
                    invCounts["风车菊"] += 2;
                } else if (rel.endsWith("w2.json")) {
                    invCounts["风车菊"] += 2;
                }
            },
            onSoloTask: (t) => {
                if (t.name === "CountInventoryItem") {
                    const item = (t.args && t.args.itemNames && t.args.itemNames[0]) || "";
                    return { [item]: invCounts[item] };
                }
                return { ok: true };
            }
        });
        await engine.runSchedulerEngine(mockModQueued.host);
        const rt28 = JSON.parse(mockModQueued.fsMem["runtime_state.json"]);
        const gr1 = (rt28.recentGoalResults || []).find(g => g.stageId === "st_q1");
        const gr2 = (rt28.recentGoalResults || []).find(g => g.stageId === "st_q2");
        const ackMod = (rt28.recentCommandAcks || []).find(a => a.seq === 1);
        const ackNoop = (rt28.recentCommandAcks || []).find(a => a.seq === 2);
        assert.strictEqual(ackMod?.status, "applied", "修改待运行第 2 项必须 applied");
        assert.strictEqual(ackNoop?.status, "noop", "不存在的 stageId 必须返回 noop");
        assert.strictEqual(gr1?.goalCount, 5, "第 1 项原目标 5 绝不能被改动");
        assert.strictEqual(gr1?.status, "achieved");
        assert.strictEqual(gr2?.goalCount, 2, "第 2 项必须按修改后的目标 2 结算");
        assert.strictEqual(gr2?.status, "achieved");
        assert.strictEqual(gr2?.gainedCount, 2);
        // 第 2 项在 w1 采到 2 个后就应达标收工，绝不该继续跑 w2/w3！
        assert.ok(!mockModQueued.executedRoutes.some(r => r.endsWith("w2.json")), "修改为 2 个后应提前达标停止，不再跑后续路线");
        passed++;
        console.log("  [PASS] 28. P1 UPDATE_QUEUED_STAGE 精准改待运行第 2 项(5->2)，第 1 项不变且提前收工");
    }

    // 29. P1 中途改单（运行中热改当前项）：第 1 项执行途中收到 UPDATE_ACTIVE_STAGE 把目标从 5 改为 2，当前阶段立即按 2 达标收工！
    {
        let injectedModA = false;
        let flowerInv = 10;
        const mockModActive = createMockHost({
            "schedule.json": JSON.stringify({
                resumeFromBreakpoint: false,
                standbyOnComplete: false,
                stages: [
                    {
                        operationId: "op_moda",
                        stageId: "st_a1",
                        groupName: "风车菊",
                        taskKind: "pathing",
                        targetItemName: "风车菊",
                        targetItemCount: 5,
                        goalMode: "delta",
                        routes: ["a1.json", "a2.json", "a3.json"]
                    }
                ]
            })
        }, {
            onRoute: (rel, fsMem) => {
                if (rel.endsWith("a1.json")) {
                    flowerInv += 2;
                    if (!injectedModA) {
                        injectedModA = true;
                        fsMem["command_queue.json"] = JSON.stringify({
                            queueGeneration: "gen_moda",
                            latestSeq: 1,
                            commands: [
                                { seq: 1, type: "UPDATE_ACTIVE_STAGE", stageId: "st_a1", targetItemCount: 2, goalMode: "delta", operationId: "op_moda" }
                            ]
                        });
                    }
                } else if (rel.endsWith("a2.json")) {
                    flowerInv += 2;
                }
            },
            onSoloTask: (t) => {
                if (t.name === "CountInventoryItem") return { "风车菊": flowerInv };
                return { ok: true };
            }
        });
        await engine.runSchedulerEngine(mockModActive.host);
        const rt29 = JSON.parse(mockModActive.fsMem["runtime_state.json"]);
        const grA = (rt29.recentGoalResults || []).find(g => g.stageId === "st_a1");
        const ackA = (rt29.recentCommandAcks || []).find(a => a.seq === 1);
        assert.strictEqual(ackA?.status, "applied", "运行中热改当前阶段必须写 applied ACK");
        assert.strictEqual(grA?.goalCount, 2, "当前运行阶段目标必须实时更新为 2");
        assert.strictEqual(grA?.status, "achieved");
        assert.ok(!mockModActive.executedRoutes.some(r => r.endsWith("a2.json")), "运行中改为 2 个且已净增 2 个后，必须立刻收工不再跑 a2");
        passed++;
        console.log("  [PASS] 29. P1 UPDATE_ACTIVE_STAGE 运行中热改当前阶段(5->2) 实时达标收工");
    }

    console.log(`\n🎉 Node.js 调度引擎测试全部通过：${passed}/${passed} PASS`);
}

runAllTests().catch(err => {
    console.error("❌ 测试失败:", err);
    process.exit(1);
});
