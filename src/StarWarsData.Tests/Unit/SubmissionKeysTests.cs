using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using StarWarsData.ApiService.Features.Chat;

namespace StarWarsData.Tests.Unit;

[TestClass]
[TestCategory(TestTiers.Unit)]
public class SubmissionKeysTests
{
    [TestMethod]
    public void ExistingByokAndAuditKeysSurviveRestartAndDisable()
    {
        var keys = Directory.CreateTempSubdirectory();
        ServiceProvider Start(bool enabled)
        {
            var services = new ServiceCollection();
            SubmissionKeys.Configure(services, true, enabled, keys.FullName);
            return services.BuildServiceProvider();
        }

        try
        {
            string byok,
                audit;
            using (var original = Start(false))
                byok = original.GetRequiredService<IDataProtectionProvider>().CreateProtector("UserSettings.OpenAiKey").Protect("synthetic");
            using (var enabled = Start(true))
            {
                var provider = enabled.GetRequiredService<IDataProtectionProvider>();
                Assert.AreEqual("synthetic", provider.CreateProtector("UserSettings.OpenAiKey").Unprotect(byok));
                audit = provider.CreateProtector("Chat.Submission.v1").Protect("message");
            }
            using var disabled = Start(false);
            var restored = disabled.GetRequiredService<IDataProtectionProvider>();
            Assert.AreEqual("message", restored.CreateProtector("Chat.Submission.v1").Unprotect(audit));
            Assert.AreEqual("synthetic", restored.CreateProtector("UserSettings.OpenAiKey").Unprotect(byok));
        }
        finally
        {
            keys.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void OnlyProductionOptInRequiresAnExistingAbsoluteWritableDirectory()
    {
        SubmissionKeys.Configure(new ServiceCollection(), true, false, null);
        SubmissionKeys.Configure(new ServiceCollection(), false, true, null);
        var keys = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var path in new[] { null, "", " ", ".", Path.Combine(keys.FullName, "missing") })
            {
                var error = Assert.Throws<InvalidOperationException>(() => SubmissionKeys.Configure(new ServiceCollection(), true, true, path));
                StringAssert.Contains(error.Message, "DataProtection:KeyDirectory");
            }
            SubmissionKeys.Configure(new ServiceCollection(), true, true, keys.FullName);
            Assert.IsEmpty(keys.GetFiles());
        }
        finally
        {
            keys.Delete();
        }
    }
}
