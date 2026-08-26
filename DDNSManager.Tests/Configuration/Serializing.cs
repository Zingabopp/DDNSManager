using DDNSManager.Lib;
using DDNSManager.Lib.Configuration;
using DDNSManager.Lib.DomainServices;
using DDNSManager.Lib.DomainServices.Cloudflare;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Text.Json;

namespace DDNSManager.Tests.Configuration;

[TestClass]
public class Serializing
{
    private static readonly IServiceSettings[] SettingsArray =
    [
        new CloudflareDnsSettings() { Name = "Cloudflare 1", Hostname = "google1.google.com", Enabled = true,
                                    IP = null, ApiKey = "abcd1234", ZoneId = "123456789" },
        new FakeSettings() { Name = "Fake 1", Hostname = "fake1.fake.com", Enabled = true,
                            IP = "50.40.30.20", Username = "fake1", Password = "1ekaf",
                            FakeSetting1 = "fake_setting", FakeSetting2 = 5 }
    ];
    private static readonly JsonSerializerOptions jsonOptions = new JsonSerializerOptions()
    {
        WriteIndented = true
    };
    [TestInitialize]
    public void Initialize()
    {
        DefaultServiceRegistration.RegisterSettingsType("FakeService", typeof(FakeSettings));
    }

    [TestMethod]
    public void Serialize()
    {
        int expectedMinutes = 10;
        int expectedHours = 5;
        int expectedDays = 1;
        ManagerSettings? settings = new ManagerSettings(new Interval(expectedMinutes, expectedHours, expectedDays), SettingsArray);
        
        string json = JsonSerializer.Serialize(settings, jsonOptions);
        Console.WriteLine(json);

        ManagerSettings? newSettings = JsonSerializer.Deserialize<ManagerSettings>(json);
        Assert.IsNotNull(newSettings);
        Assert.HasCount(2, newSettings.ServiceSettings);
        Assert.IsTrue(settings.Equals(newSettings));
    }
}
