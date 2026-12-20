using NUnit.Framework;

/// <summary>Loopback-only network guard, on only while this assembly's tests run. Global namespace so it covers the whole assembly.</summary>
[SetUpFixture]
public class ObjectHooksEditModeNetworkGuardFixture
{
    [OneTimeSetUp]
    public void GuardOn() => MoodyBlues.MoodyBluesNetworkGuard.LoopbackOnly = true;

    [OneTimeTearDown]
    public void GuardOff() => MoodyBlues.MoodyBluesNetworkGuard.LoopbackOnly = false;
}
