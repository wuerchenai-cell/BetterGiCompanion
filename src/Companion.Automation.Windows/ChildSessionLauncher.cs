using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;

namespace Companion.Automation.Windows;

/// <summary>
/// Windows 桌面分身（ChildSession）会话探测与跨会话 COM TaskScheduler 静默注入器
/// </summary>
public static class ChildSessionLauncher
{
    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSGetChildSessionId(out uint pSessionId);

    public static bool IsChildOrRemoteSession() =>
        System.Windows.Forms.SystemInformation.TerminalServerSession;

    public static bool TryGetActiveChildSessionId(bool hintChildSession, out uint childSessionId)
    {
        childSessionId = 0;
        try
        {
            int curSid = Process.GetCurrentProcess().SessionId;
            if (WTSGetChildSessionId(out uint wtsSid) && wtsSid > 0 && wtsSid != (uint)curSid)
            {
                // V2-Bug-04 修复：仅当目标子会话中真实运行着 BetterGI（或原神）进程时才判定为活跃分身，杜绝仅打开空壳窗时短路主桌面 UIA！
                var bgiProcs = Process.GetProcessesByName("BetterGI");
                try
                {
                    if (bgiProcs.Any(p => p.SessionId == (int)wtsSid))
                    {
                        childSessionId = wtsSid;
                        return true;
                    }
                }
                finally { foreach (var p in bgiProcs) p.Dispose(); }

                foreach (string gameName in new[] { "YuanShen", "GenshinImpact" })
                {
                    var gameProcs = Process.GetProcessesByName(gameName);
                    try
                    {
                        if (gameProcs.Any(p => p.SessionId == (int)wtsSid))
                        {
                            childSessionId = wtsSid;
                            return true;
                        }
                    }
                    finally { foreach (var p in gameProcs) p.Dispose(); }
                }
            }

            var all = Process.GetProcessesByName("BetterGI");
            try
            {
                var child = all.FirstOrDefault(p => p.SessionId != curSid && p.SessionId > 0);
                if (child != null)
                {
                    childSessionId = (uint)child.SessionId;
                    return true;
                }
            }
            finally { foreach (var p in all) p.Dispose(); }
        }
        catch { }
        return false;
    }

    public static (bool Ok, string Error) LaunchInChildSession(uint childSessionId, string executablePath, string arguments, string workingDirectory)
    {
        object? service = null, folder = null, taskDef = null, regInfo = null, settings = null, principal = null, actions = null, action = null, registered = null, running = null;
        string taskName = $"BgiCompanion_Child_{Guid.NewGuid():N}";

        try
        {
            var svcType = Type.GetTypeFromProgID("Schedule.Service");
            if (svcType == null) return (false, "系统缺少 Task Scheduler COM 组件");
            service = Activator.CreateInstance(svcType);
            if (service == null) return (false, "无法初始化 Task Scheduler COM 实例");

            svcType.InvokeMember("Connect", BindingFlags.InvokeMethod, null, service, null);
            folder = svcType.InvokeMember("GetFolder", BindingFlags.InvokeMethod, null, service, new object[] { "\\" });
            taskDef = svcType.InvokeMember("NewTask", BindingFlags.InvokeMethod, null, service, new object[] { 0 });
            if (folder == null || taskDef == null) return (false, "无法创建瞬态计划任务");

            var tdType = taskDef.GetType();
            regInfo = tdType.InvokeMember("RegistrationInfo", BindingFlags.GetProperty, null, taskDef, null);
            regInfo?.GetType().InvokeMember("Description", BindingFlags.SetProperty, null, regInfo, new object[] { "BetterGI Companion ChildSession Helper" });

            settings = tdType.InvokeMember("Settings", BindingFlags.GetProperty, null, taskDef, null);
            if (settings != null)
            {
                var st = settings.GetType();
                st.InvokeMember("Enabled", BindingFlags.SetProperty, null, settings, new object[] { true });
                st.InvokeMember("AllowDemandStart", BindingFlags.SetProperty, null, settings, new object[] { true });
                st.InvokeMember("DisallowStartIfOnBatteries", BindingFlags.SetProperty, null, settings, new object[] { false });
                st.InvokeMember("StopIfGoingOnBatteries", BindingFlags.SetProperty, null, settings, new object[] { false });
            }

            string userId = WindowsIdentity.GetCurrent().Name;
            principal = tdType.InvokeMember("Principal", BindingFlags.GetProperty, null, taskDef, null);
            if (principal != null)
            {
                var pt = principal.GetType();
                pt.InvokeMember("UserId", BindingFlags.SetProperty, null, principal, new object[] { userId });
                pt.InvokeMember("LogonType", BindingFlags.SetProperty, null, principal, new object[] { 3 }); // INTERACTIVE_TOKEN
                pt.InvokeMember("RunLevel", BindingFlags.SetProperty, null, principal, new object[] { 1 });  // HIGHEST
            }

            actions = tdType.InvokeMember("Actions", BindingFlags.GetProperty, null, taskDef, null);
            action = actions?.GetType().InvokeMember("Create", BindingFlags.InvokeMethod, null, actions, new object[] { 0 });
            if (action == null) return (false, "无法创建 ExecAction");

            var at = action.GetType();
            at.InvokeMember("Path", BindingFlags.SetProperty, null, action, new object[] { executablePath });
            at.InvokeMember("Arguments", BindingFlags.SetProperty, null, action, new object[] { arguments });
            at.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, action, new object[] { workingDirectory });

            registered = folder.GetType().InvokeMember("RegisterTaskDefinition", BindingFlags.InvokeMethod, null, folder,
                new object?[] { taskName, taskDef, 2, userId, null, 3, null });
            if (registered == null) return (false, "注册瞬态任务失败");

            running = registered.GetType().InvokeMember("RunEx", BindingFlags.InvokeMethod, null, registered,
                new object?[] { null, 4, (int)childSessionId, null });

            if (running != null)
            {
                // Bug-18 彻底加固：轮询确认目标会话出现新子进程句柄（单文件解压拉起窗口）或满 900ms 再删除瞬态任务！
                string procName = System.IO.Path.GetFileNameWithoutExtension(executablePath);
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 900)
                {
                    Thread.Sleep(120);
                    var spawned = Process.GetProcessesByName(procName);
                    try
                    {
                        if (spawned.Any(p => p.SessionId == (int)childSessionId)) break;
                    }
                    finally { foreach (var p in spawned) p.Dispose(); }
                }
                return (true, string.Empty);
            }
            return (false, "RunEx 未返回活动运行实例");
        }
        catch (Exception ex)
        {
            return (false, ex.InnerException?.Message ?? ex.Message);
        }
        finally
        {
            if (folder != null)
            {
                try { folder.GetType().InvokeMember("DeleteTask", BindingFlags.InvokeMethod, null, folder, new object[] { taskName, 0 }); } catch { }
            }
            ReleaseCom(running); ReleaseCom(registered); ReleaseCom(action); ReleaseCom(actions);
            ReleaseCom(principal); ReleaseCom(settings); ReleaseCom(regInfo); ReleaseCom(taskDef);
            ReleaseCom(folder); ReleaseCom(service);
        }
    }

    private static void ReleaseCom(object? o)
    {
        if (o != null && Marshal.IsComObject(o)) try { Marshal.FinalReleaseComObject(o); } catch { }
    }
}
