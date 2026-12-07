using DesktopOrganizer.Core;

namespace DesktopOrganizer.Tests;

public class PopupControllerTests
{
    [Fact]
    public void PointerEnterHotZone_AfterShowDelay_Opens()
    {
        var fake = new FakeDelayScheduler();
        var openCount = 0;
        var closeCount = 0;
        var c = new PopupController(fake, () => openCount++, () => closeCount++);

        c.OnHotZoneEnter();
        Assert.Equal(0, openCount);
        fake.Flush("show");
        Assert.Equal(1, openCount);
        Assert.True(c.IsOpen);
    }

    [Fact]
    public void LeaveBoth_AfterHideDelay_Closes()
    {
        var fake = new FakeDelayScheduler();
        var c = new PopupController(fake, () => { }, () => { });
        c.OnHotZoneEnter();
        fake.Flush("show");
        c.OnHotZoneLeave();
        c.OnPanelLeave();
        Assert.True(c.IsOpen);
        fake.Flush("hide");
        Assert.False(c.IsOpen);
    }

    [Fact]
    public void EnterPanel_CancelsHide()
    {
        var fake = new FakeDelayScheduler();
        var c = new PopupController(fake, () => { }, () => { });
        c.OnHotZoneEnter();
        fake.Flush("show");
        c.OnHotZoneLeave();
        Assert.True(fake.Has("hide"));
        c.OnPanelEnter();
        Assert.False(fake.Has("hide"));
        Assert.True(c.IsOpen);
    }

    [Fact]
    public void AutoHideBlocked_LeavesPanelOpen()
    {
        var fake = new FakeDelayScheduler();
        var isBlocked = true;
        var c = new PopupController(
            fake,
            () => { },
            () => { },
            () => isBlocked);

        c.OnHotZoneEnter();
        fake.Flush("show");
        c.OnHotZoneLeave();
        fake.Flush("hide");

        Assert.True(c.IsOpen);

        isBlocked = false;
        c.OnPanelLeave();
        fake.Flush("hide");
        Assert.False(c.IsOpen);
    }

    [Fact]
    public void Toggle_FromTray_OpensAndClosesImmediately()
    {
        var fake = new FakeDelayScheduler();
        var c = new PopupController(fake, () => { }, () => { });
        c.Toggle();
        Assert.True(c.IsOpen);
        c.Toggle();
        Assert.False(c.IsOpen);
    }

    [Fact]
    public void InputGraceEnds_ClosesWithoutAnotherPointerEvent()
    {
        var scheduler = new FakeDelayScheduler();
        var blocked = true;
        var controller = new PopupController(scheduler, () => { }, () => { }, () => blocked);
        controller.OnHotZoneEnter();
        scheduler.Flush("show");
        controller.OnHotZoneLeave();
        scheduler.Flush("hide");
        Assert.True(controller.IsOpen);
        Assert.True(scheduler.Has("hide"));

        blocked = false;
        scheduler.Flush("hide");
        Assert.False(controller.IsOpen);
    }

    [Fact]
    public void RequestCloseImmediate_ClosesAndCancelsPending()
    {
        var fake = new FakeDelayScheduler();
        var c = new PopupController(fake, () => { }, () => { });
        c.OnHotZoneEnter();
        c.RequestCloseImmediate();
        Assert.False(c.IsOpen);
        Assert.False(fake.Has("show"));
    }

    [Fact]
    public void PointerReturnsDuringAutoHide_ReopensWithoutDelay()
    {
        var scheduler = new FakeDelayScheduler();
        var opens = 0;
        var controller = new PopupController(scheduler, () => opens++, () => { });
        controller.OnHotZoneEnter();
        scheduler.Flush("show");
        controller.OnHotZoneLeave();
        scheduler.Flush("hide");
        Assert.False(controller.IsOpen);

        controller.OnPanelEnter();
        Assert.True(controller.IsOpen);
        Assert.Equal(2, opens);
        Assert.False(scheduler.Has("hide"));
    }

    [Fact]
    public void ExplicitClose_PointerEnterDoesNotReopen()
    {
        var scheduler = new FakeDelayScheduler();
        var controller = new PopupController(scheduler, () => { }, () => { });
        controller.Toggle();
        controller.RequestCloseImmediate();
        controller.OnPanelEnter();
        Assert.False(controller.IsOpen);
    }

    [Fact]
    public void PointerReturnsDuringInputGrace_CancelsPendingHide()
    {
        var scheduler = new FakeDelayScheduler();
        var blocked = true;
        var controller = new PopupController(scheduler, () => { }, () => { }, () => blocked);
        controller.Toggle();
        controller.OnPanelLeave();
        scheduler.Flush("hide");
        Assert.True(scheduler.Has("hide"));
        controller.OnPanelEnter();
        blocked = false;
        scheduler.Flush("hide");
        Assert.True(controller.IsOpen);
        Assert.False(scheduler.Has("hide"));
    }
}
