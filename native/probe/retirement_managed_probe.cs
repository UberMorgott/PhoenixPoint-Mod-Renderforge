// Critical driver methods are copied verbatim by run_retirement_probe.ps1; Unity/vendor boundaries are fake.
using System;
using UnityEngine;
using UnityEngine.Rendering;
namespace UnityEngine {
 public class Object { public static int Destroyed; public static void Destroy(object o) { Destroyed++; } }
 public class MonoBehaviour : Object { public GameObject gameObject = new GameObject(); protected static void DontDestroyOnLoad(object o) {} }
 public enum HideFlags { HideAndDontSave }
 public class GameObject { public string name; public HideFlags hideFlags; public GameObject(string n="") {name=n;} public T AddComponent<T>() where T:new() {return new T();} }
 public class Camera { public static Action<Camera> onPostRender; public GameObject gameObject=new GameObject(); }
 public class RenderTexture { public int Releases; public void Release() {Releases++;} }
 public enum KeyCode { LeftControl,RightControl,LeftAlt,RightAlt }
 public static class Input { public static bool GetKey(KeyCode k)=>false; public static bool GetKeyDown(KeyCode k)=>false; }
 public static class Time { public static float unscaledTime=1, unscaledDeltaTime=0.016f; public static int frameCount=1; }
 public static class Screen { public static int width=2560, height=1440; }
 public static class GL { public static int Queued; public static void IssuePluginEvent(IntPtr f,int id) {Queued++;} }
}
namespace UnityEngine.LowLevel {
 public struct PlayerLoopSystem { public Type type; public PlayerLoopSystem[] subSystemList; public UpdateFunction updateDelegate; public delegate void UpdateFunction(); }
 public static class PlayerLoop { public static bool ThrowOnSet; static PlayerLoopSystem cur=new PlayerLoopSystem{subSystemList=new[]{new PlayerLoopSystem{type=typeof(UnityEngine.PlayerLoop.Initialization)},new PlayerLoopSystem{type=typeof(UnityEngine.PlayerLoop.PreLateUpdate)}}}; public static PlayerLoopSystem GetCurrentPlayerLoop()=>cur; public static void SetPlayerLoop(PlayerLoopSystem l){ if(ThrowOnSet) throw new InvalidOperationException("mock PlayerLoop failure"); cur=l; } }
}
namespace UnityEngine.PlayerLoop { public struct Initialization {} public struct PreLateUpdate {} }
namespace UnityEngine.Rendering { public class CommandBuffer { public int Releases; public void Release() {Releases++;} } }
namespace Renderforge {
 enum FrameGenMode { Off, X2, X3, X4 } enum Feature { FrameGen }
 enum RenderforgeMode { Off } enum DebugView { None } enum UpscalerKind { Off }
 class DlssConfig { public FrameGenMode FrameGen=FrameGenMode.X2; public KeyCode ToggleHotkey,OverlayHotkey; }
 static class Availability { public static bool IsD3D12=true,IsNvidia=true,IsIntel=false; public static string Reason(Feature f)=>null; }
 static class Upscalers { public static bool SlDllsPresent=true,XessFgDllsPresent=true,FsrFgDllPresent=true; }
 static class Overlay { public static int FgFps; }
 class Log { public void LogInfo(string s){} public void LogWarning(string s){} public void LogError(string s){} }
 static class Diagnostics { public static bool Sampling=false; public static void SampleFrame(float dt){} }
 class RenderforgeMod { public static RenderforgeMod Instance=new RenderforgeMod(); public Log Logger=new Log(); public DlssConfig Cfg=new DlssConfig(); public static string ModDir=""; public static void ApplyFrameRate(){} public static void Toggle(){} public static void ToggleOverlay(){} }
 static class MipBias { public static void Reset(){} public static void Reapply(){} }
 static class Native {
 public const int FG_PROVIDER_NONE=0,FG_PROVIDER_DLSS=1,FG_PROVIDER_FSR=2,FG_PROVIDER_XESS=3,FG_ERR_NO_PROVIDER=4,FG_ERR_PROVIDER_FAILED=5,FG_ERR_UNSUPPORTED_MULTIPLIER=6,FG_ERR_CAPS_UNAVAILABLE=7,FG_OK=0,DLSS_EV_RELEASE=3,FG_PACER_HELD=1,FG_PACER_GENERATING=2;
 public static IntPtr Handle=(IntPtr)1; public static int ShutdownReady=1,Alive=0,InitCalls,Result=1,InitRc=0,PacerState=FG_PACER_GENERATING;
 public static int Fg_Pump()=>ShutdownReady; public static int Fg_Shutdown(){if(ShutdownReady==1)Alive=0; return ShutdownReady;}
 public static int Fg_Alive()=>Alive; public static int Fg_Provider()=>FG_PROVIDER_DLSS; public static uint Fg_Caps()=>1;
 public static int Fg_Init(int p,uint m,string dir){InitCalls++; if(InitRc!=0) return InitRc; Alive=1;return 0;} public static void Fg_SetEnabled(int on){}
 public static string Fg_Status()=>"mock"; public static int Fg_PacerState()=>PacerState; public static string Fg_Reason()=>"mock";
 public static int Dlss_Passthrough(int i)=>0; public static uint Fg_FrameBegin(int pace)=>1; public static void Fg_SimEnd(){} public static uint Fg_PreparedCount()=>prepared++; static uint prepared; public static void Fg_SetMainPacing(int on){} public static void Dlss_BeginRelease(){Result=0;} public static int Dlss_ReleaseStatus()=>Result;
 }
 partial class DlssDriver : MonoBehaviour {
 public static DlssDriver Instance {get;private set;}
 private enum Gen { Idle,Creating,Live,Releasing }
 internal bool Retiring => gen == Gen.Releasing;
 private Gen gen; private bool shutdownRequested,releaseQueued,broken,destroyed,switchPending,levelSweepPending; private static bool quitting; private static DlssDriver orphan;
 private RenderforgeMode wantMode; private UpscalerKind switchTo; private int genFrames;
 private RenderTexture colorRT,depthRT,mvRT,outRT; private CommandBuffer cbCopy,cbEval,cbPresent; private Camera present;
 private IntPtr colorPtr,depthPtr,mvPtr,outPtr,evFn; private int lastScreenW,lastScreenH; private float mipReapplyAt;
 private void Detach(){} private void OnCameraPostRender(Camera c){}
 private int stepCalls; private void Step(){stepCalls++;} private void Fail(string why){throw new Exception(why);}
 internal static void RunProbe() {
 var cfg=new DlssConfig(); FrameGen.Apply(cfg); Check(FrameGen.Live,"FG starts");
 Native.ShutdownReady=0; Check(!FrameGen.Release() && FrameGen.Retiring && !FrameGen.Live,"pending separate from live");
 int inits=Native.InitCalls; FrameGen.Apply(cfg); FrameGen.Retry(); Check(Native.InitCalls==inits,"no reinit while pending");
 var d=Create(); var rt=new RenderTexture(); var cb=new CommandBuffer(); d.colorRT=rt; d.cbEval=cb; d.gen=Gen.Live;
 d.broken=true; d.RequestShutdown(); Check(d.shutdownRequested,"disable owns retirement");
 for(int i=0;i<150;i++)Check(!d.TryRetire() && rt.Releases==0 && cb.Releases==0 && GL.Queued==0,"FG pending keeps Unity resources");
 var resumed=Create(); Check(ReferenceEquals(resumed,d) && !d.shutdownRequested && !d.broken,"re-enable reuses sole retirement owner");
 Native.ShutdownReady=1; Check(!d.TryRetire() && GL.Queued==1,"FG complete queues render ack");
 for(int i=0;i<150;i++)Check(!d.TryRetire() && GL.Queued==1 && rt.Releases==0,"queued event cannot duplicate or free early");
 Native.Result=-1; Check(!d.TryRetire() && GL.Queued==2 && rt.Releases==0,"GPU pending queues single retry");
 Native.Result=1; Check(d.TryRetire() && rt.Releases==1 && cb.Releases==1,"GPU completion releases Unity resources once");
 Check(d.TryRetire() && rt.Releases==1 && cb.Releases==1,"repeat retirement idempotent");
 d.gen=Gen.Idle; Time.unscaledTime+=1; FrameGen.Apply(cfg); Check(FrameGen.Live && Native.InitCalls==inits+1,"FG resumes after retirement");
 FrameGen.Stop(); Check(!FrameGen.Live && !FrameGen.Retiring,"normal stop");
 d.RequestShutdown(); d.gen=Gen.Idle; d.broken=true; d.Update(); Check(d.stepCalls==1,"broken idle still reaches shutdown step");
 d.colorRT=new RenderTexture(); Native.ShutdownReady=0; d.OnDestroy(); Check(ReferenceEquals(orphan,d) && Instance!=null && !ReferenceEquals(Instance,d),"unexpected destruction transfers one owner");
 var orphanRt=d.colorRT; Instance.Update(); Check(orphanRt.Releases==0 && ReferenceEquals(orphan,d),"successor retains pending orphan");
 Native.ShutdownReady=1; Instance.Update(); Native.Result=1; Instance.Update();
 Check(orphan==null && orphanRt.Releases==1,"successor drains orphan once");
 // Med #5: FG_ERR_CAPS_UNAVAILABLE is transient and does not poison failed/unsupportedByMult.
 FrameGen.Reset(); Native.InitRc=Native.FG_ERR_CAPS_UNAVAILABLE; Time.unscaledTime+=1;
 var cfg3=new DlssConfig{FrameGen=FrameGenMode.X3}; FrameGen.Apply(cfg3);
 Check(!FrameGen.Live && !FrameGen.Exhausted,"FG_ERR_CAPS_UNAVAILABLE does not mark provider failed");
 Native.InitRc=0; Time.unscaledTime+=1; FrameGen.Retry();
 Check(FrameGen.Live && FrameGen.OutputMultiplier==3,"FG_ERR_CAPS_UNAVAILABLE retries cleanly");
 // Med #10: PlayerLoop hook exception routes to PacingFailed and tears down instead of leaving chain stuck live.
 FrameGen.Stop(); UnityEngine.LowLevel.PlayerLoop.ThrowOnSet=true; Time.unscaledTime+=1;
 FrameGen.Apply(cfg);
 Check(!FrameGen.Live && FrameGen.Exhausted,"PlayerLoop hook failure routes to PacingFailed");
 UnityEngine.LowLevel.PlayerLoop.ThrowOnSet=false; FrameGen.Reset();
 // Med #4: persistent !FG_PACER_GENERATING while Prepare still advances triggers Starved() teardown.
 Time.unscaledTime+=1; FrameGen.Apply(cfg); Check(FrameGen.Live,"FG restarts after Reset");
 var initSub=UnityEngine.LowLevel.PlayerLoop.GetCurrentPlayerLoop().subSystemList[0].subSystemList[0];
 Native.PacerState=0;
 for(int i=0;i<125;i++){ FrameGen.Fed(); Time.unscaledTime+=0.02f; Time.frameCount++; initSub.updateDelegate(); }
 FrameGen.Pump();
 Check(!FrameGen.Live,"persistent !generating triggers Starved teardown even when Prepare advances");
 Native.PacerState=Native.FG_PACER_GENERATING; FrameGen.Reset();
 Console.WriteLine("managed retirement probe: PASS "+checks+" checks (source-linked FrameGen + verbatim driver retirement methods)");
 }
 private static int checks; private static void Check(bool v,string label){checks++;if(!v)throw new Exception(label);}
 }
 class Program { static void Main()=>DlssDriver.RunProbe(); }
}
