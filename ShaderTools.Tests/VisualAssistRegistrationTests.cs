using Microsoft.Win32;
using ShaderTools.VisualStudio.Services;
using System.Runtime.Versioning;
using Xunit;

namespace ShaderTools.Tests;

[SupportedOSPlatform("windows")]
public sealed class VisualAssistRegistrationTests : IDisposable
{
    private readonly string path = @"Software\ShaderTools.Tests." + Guid.NewGuid().ToString("N");
    private readonly RegistryKey key;

    public VisualAssistRegistrationTests()
    {
        key = Registry.CurrentUser.CreateSubKey(path);
        key.SetValue("ExtPlainText", ".txt;.FRAG;");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void RoundTripRestoresExactPriorValues(int initialRestriction)
    {
        if (initialRestriction >= 0)
            key.SetValue("RestrictVaToPrimaryFileTypes", new byte[] { (byte)initialRestriction });
        Assert.False(VisualAssistRegistration.IsEnabled(key));
        SetEnabled(true);
        SetEnabled(true);
        Assert.True(VisualAssistRegistration.IsEnabled(key));
        Assert.Equal("shader-tools-glsl;shader-tools-hlsl;", key.GetValue("CustomContentTypes"));
        Assert.Equal(".txt;.FRAG;.hlsl;", key.GetValue("ExtPlainText"));
        Assert.Equal(new byte[] { 0 }, (byte[]?)key.GetValue("RestrictVaToPrimaryFileTypes"));

        SetEnabled(false);
        SetEnabled(false);
        Assert.False(VisualAssistRegistration.IsEnabled(key));
        Assert.Null(key.GetValue("CustomContentTypes"));
        Assert.Equal(".txt;.FRAG;", key.GetValue("ExtPlainText"));
        Assert.Equal(initialRestriction < 0 ? null : new byte[] { (byte)initialRestriction },
            (byte[]?)key.GetValue("RestrictVaToPrimaryFileTypes"));
    }

    [Fact]
    public void DisablePreservesManualEntriesAndLaterChanges()
    {
        key.SetValue("CustomContentTypes", "SHADER-TOOLS-HLSL;another");
        SetEnabled(true);
        key.SetValue("CustomContentTypes", key.GetValue("CustomContentTypes") + "later;");
        key.SetValue("ExtPlainText", ".FRAG;.hlsl;.log;");
        key.SetValue("RestrictVaToPrimaryFileTypes", new byte[] { 1 });
        SetEnabled(false);
        Assert.Equal("SHADER-TOOLS-HLSL;another;later;", key.GetValue("CustomContentTypes"));
        Assert.Equal(".FRAG;.log;", key.GetValue("ExtPlainText"));
        Assert.Equal(new byte[] { 1 }, (byte[]?)key.GetValue("RestrictVaToPrimaryFileTypes"));
    }

    [Fact]
    public void RemovesNewlyCreatedValuesAndRestoresMissingSeparator()
    {
        key.DeleteValue("ExtPlainText");
        key.SetValue("CustomContentTypes", "custom");
        SetEnabled(true);
        Assert.Equal(".frag;.hlsl;", key.GetValue("ExtPlainText"));
        Assert.Equal("custom;shader-tools-glsl;shader-tools-hlsl;", key.GetValue("CustomContentTypes"));
        SetEnabled(false);
        Assert.Null(key.GetValue("ExtPlainText"));
        Assert.Equal("custom", key.GetValue("CustomContentTypes"));
    }

    [Fact]
    public void InvalidSettingLeavesTheExistingProfileAlone()
    {
        key.SetValue("RestrictVaToPrimaryFileTypes", "custom value");
        Assert.Throws<InvalidDataException>(() => SetEnabled(true));
        Assert.Equal(".txt;.FRAG;", key.GetValue("ExtPlainText"));
        Assert.Null(key.GetValue("CustomContentTypes"));
        Assert.False(VisualAssistRegistration.IsEnabled(key));
    }

    [Fact]
    public void LastChoiceWinsAcrossWindowsAndVaCanSaveBeforeExit()
    {
        Schedule(true);
        Schedule(false);
        Assert.False(VisualAssistRegistration.IsEnabled(key));
        VisualAssistRegistration.ApplyPending(key);
        Assert.Null(key.GetValue("CustomContentTypes"));

        Schedule(true);
        Assert.True(VisualAssistRegistration.IsEnabled(key));
        Assert.Null(key.GetValue("CustomContentTypes"));
        key.SetValue("ExtPlainText", ".log;.txt;");
        key.SetValue("RestrictVaToPrimaryFileTypes", new byte[] { 1 });
        VisualAssistRegistration.ApplyPending(key);
        Assert.Equal(".log;.txt;.frag;.hlsl;", key.GetValue("ExtPlainText"));
        Schedule(false);
        Assert.False(VisualAssistRegistration.IsEnabled(key));
        Assert.Equal(new byte[] { 0 }, (byte[]?)key.GetValue("RestrictVaToPrimaryFileTypes"));
        VisualAssistRegistration.ApplyPending(key);
        Assert.Equal(".log;.txt;", key.GetValue("ExtPlainText"));
        Assert.Equal(new byte[] { 1 }, (byte[]?)key.GetValue("RestrictVaToPrimaryFileTypes"));
    }

    [Fact]
    public void StartupRepairsAnOverwrittenRegistrationAndKeepsItsRollbackData()
    {
        key.SetValue("RestrictVaToPrimaryFileTypes", new byte[] { 1 });
        SetEnabled(true);
        key.SetValue("ExtPlainText", ".txt;.FRAG;.user;");
        key.SetValue("RestrictVaToPrimaryFileTypes", new byte[] { 1 });
        Assert.Equal(1, Schedule(null));
        VisualAssistRegistration.ApplyPending(key);
        Assert.Equal(".txt;.FRAG;.user;.hlsl;", key.GetValue("ExtPlainText"));
        Assert.Equal(0, Schedule(null));
        SetEnabled(false);
        Assert.Equal(".txt;.FRAG;.user;", key.GetValue("ExtPlainText"));
        Assert.Equal(new byte[] { 1 }, (byte[]?)key.GetValue("RestrictVaToPrimaryFileTypes"));
    }

    [Fact]
    public void StartupRetriesPendingChangesAndLaunchFailurePreservesPriorChoice()
    {
        Assert.Equal(0, Schedule(null));
        Schedule(true);
        Assert.Throws<IOException>(() => VisualAssistRegistration.Schedule(key, false, [], [],
            () => throw new IOException("Failed to launch")));
        Assert.Equal(1, Schedule(null));
        VisualAssistRegistration.ApplyPending(key);
        Assert.Equal(".txt;.FRAG;.hlsl;", key.GetValue("ExtPlainText"));
    }

    private int Schedule(bool? enabled)
    {
        int starts = 0;
        VisualAssistRegistration.Schedule(key, enabled, ["shader-tools-glsl", "shader-tools-hlsl"], [".frag", ".hlsl"], () => starts++);
        return starts;
    }

    private void SetEnabled(bool enabled)
    {
        Schedule(enabled);
        VisualAssistRegistration.ApplyPending(key);
    }

    public void Dispose()
    {
        key.Dispose();
        Registry.CurrentUser.DeleteSubKey(path);
    }
}
