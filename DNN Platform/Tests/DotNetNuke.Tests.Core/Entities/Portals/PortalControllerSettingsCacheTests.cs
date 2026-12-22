// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information
namespace DotNetNuke.Tests.Core.Entities.Portals
{
    using System;
    using System.Collections.Generic;
    using System.Collections.Specialized;
    using System.Data;
    using System.IO;
    using System.Web;

    using DotNetNuke.Abstractions.Application;
    using DotNetNuke.Abstractions.Logging;
    using DotNetNuke.Abstractions.Security;
    using DotNetNuke.Abstractions.Security.Permissions;
    using DotNetNuke.Abstractions.Modules;
    using DotNetNuke.Common;
    using DotNetNuke.ComponentModel;
    using DotNetNuke.Data;
    using DotNetNuke.Entities.Modules;
    using DotNetNuke.Entities.Portals;
    using DotNetNuke.Entities.Users;
    using DotNetNuke.Services.Cache;
    using DotNetNuke.Services.Localization;
    using DotNetNuke.Tests.Utilities;
    using DotNetNuke.Tests.Utilities.Fakes;
    using DotNetNuke.Tests.Utilities.Mocks;

    using Microsoft.Extensions.DependencyInjection;

    using Moq;

    using NUnit.Framework;

    /// <summary>Reproduction of https://github.com/dnnsoftware/Dnn.Platform/issues/7249.</summary>
    [TestFixture]
    public class PortalControllerSettingsCacheTests
    {
        private const string SettingName = "MyCustomSetting";

        // DataCache's private dictionary is static, so each test uses its own portal ID.
        private static int nextPortalId = 7249;

        private int portalId;
        private Dictionary<string, string> database;
        private Mock<DataProvider> dataProvider;
        private FakeServiceProvider serviceProvider;
        private IPortalController portalController;

        [SetUp]
        public void SetUp()
        {
            this.portalId = nextPortalId++;
            this.database = new Dictionary<string, string>();

            MockComponentProvider.ResetContainer();
            this.dataProvider = MockComponentProvider.CreateDataProvider();
            this.dataProvider
                .Setup(d => d.GetPortalSettings(this.portalId, It.IsAny<string>()))
                .Returns(() => this.ReadDatabase());
            this.dataProvider
                .Setup(d => d.UpdatePortalSetting(this.portalId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>()))
                .Callback((int _, string name, string value, int _, string _, bool _) => this.database[name] = value);

            var hostSettings = Mock.Of<IHostSettings>();
            ComponentFactory.RegisterComponentInstance<CachingProvider>(new RuntimeCachingProvider(hostSettings));

            var locales = new Dictionary<string, Locale>(StringComparer.OrdinalIgnoreCase)
            {
                ["de-DE"] = new Locale { Code = "de-DE" },
                ["en-US"] = new Locale { Code = "en-US" },
            };
            var localeController = new Mock<ILocaleController>();
            localeController.Setup(l => l.GetLocales(this.portalId)).Returns(locales);
            LocaleController.SetTestableInstance(localeController.Object);

            var userController = new Mock<IUserController>();
            userController.Setup(u => u.GetCurrentUserInfo()).Returns(new UserInfo { UserID = 1 });
            UserController.SetTestableInstance(userController.Object);

            this.serviceProvider = FakeServiceProvider.Setup(
                services =>
                {
                    services.AddSingleton(hostSettings);
                    services.AddSingleton(this.dataProvider.Object);
                },
                setupHttpContextScope: false);

            this.portalController = new PortalController(
                Mock.Of<IBusinessControllerProvider>(),
                hostSettings,
                Mock.Of<IApplicationStatusInfo>(a => a.Status == UpgradeStatus.None),
                Mock.Of<IEventLogger>(),
                Mock.Of<ICryptographyProvider>(),
                Mock.Of<IPermissionDefinitionService>());
            PortalController.SetTestableInstance(this.portalController);
        }

        [TearDown]
        public void TearDown()
        {
            HttpContext.Current = null;
            PortalController.ClearInstance();
            LocaleController.ClearInstance();
            UserController.ClearInstance();
            this.serviceProvider.Dispose();
        }

        [Test]
        public void UpdatePortalSetting_RefreshesEveryEnabledCulture()
        {
            this.AssertMissing("de-DE");
            this.AssertMissing("en-US");

            this.Update("value");

            Assert.Multiple(() =>
            {
                Assert.That(this.Read("de-DE"), Is.EqualTo("value"));
                Assert.That(this.Read("en-US"), Is.EqualTo("value"));
            });
        }

        [TestCase("de-de", TestName = "UpdatePortalSetting_RefreshesLowerCaseCulture")]
        [TestCase("fr-FR", TestName = "UpdatePortalSetting_RefreshesCultureThatIsNotEnabled")]
        public void UpdatePortalSetting_RefreshesCulture(string cultureCode)
        {
            this.AssertMissing(cultureCode);

            this.Update("value");

            Assert.That(this.Read(cultureCode), Is.EqualTo("value"));
        }

        [Test]
        public void UpdatePortalSetting_RefreshesActiveCultureTakenFromLanguageQueryString()
        {
            // The active language is the raw query string value. Only /language/xx-xx/ paths are normalized by the URL rewriter.
            this.SetLanguageQueryString("de-de");
            Assert.That(this.portalController.GetPortalSettings(this.portalId), Does.Not.ContainKey(SettingName));

            this.Update("value");

            Assert.That(this.portalController.GetPortalSettings(this.portalId), Does.ContainKey(SettingName));
        }

        [Test]
        public void UpdatePortalSetting_RefreshesOtherCultureWithinSameRequest()
        {
            HttpContext.Current = new HttpContext(
                new HttpRequest(string.Empty, "http://localhost/", string.Empty),
                new HttpResponse(new StringWriter()));
            this.SetLanguageQueryString("en-US");
            this.AssertMissing("de-DE");
            this.AssertMissing("en-US");

            this.Update("value");

            Assert.Multiple(() =>
            {
                Assert.That(this.Read("en-US"), Is.EqualTo("value"), "active culture");
                Assert.That(this.Read("de-DE"), Is.EqualTo("value"), "other culture");
            });
        }

        [Test]
        public void UpdatePortalSetting_IsNotUndoneByReadThatStartedBeforeIt()
        {
            // The first read takes its rows, then another request saves the setting before those rows are cached.
            var updated = false;
            this.dataProvider
                .Setup(d => d.GetPortalSettings(this.portalId, "de-DE"))
                .Returns(() =>
                {
                    var rows = this.ReadDatabase();
                    if (!updated)
                    {
                        updated = true;
                        this.Update("value");
                    }

                    return rows;
                });

            this.Read("de-DE");

            Assert.That(this.Read("de-DE"), Is.EqualTo("value"));
        }

        private void AssertMissing(string cultureCode) => Assert.That(this.Read(cultureCode), Is.Empty);

        private string Read(string cultureCode)
            => PortalController.GetPortalSetting(this.portalController, SettingName, this.portalId, string.Empty, cultureCode);

        private void Update(string value)
            => PortalController.UpdatePortalSetting(this.portalController, this.portalId, SettingName, value);

        private void SetLanguageQueryString(string cultureCode)
        {
            var context = HttpContextHelper.RegisterMockHttpContext();
            Mock.Get(context.Object.Request)
                .SetupGet(r => r.QueryString)
                .Returns(new NameValueCollection { ["language"] = cultureCode });
        }

        private IDataReader ReadDatabase()
        {
            var table = new DataTable();
            table.Columns.Add("SettingName", typeof(string));
            table.Columns.Add("SettingValue", typeof(string));
            foreach (var setting in this.database)
            {
                table.Rows.Add(setting.Key, setting.Value);
            }

            return table.CreateDataReader();
        }

        private class RuntimeCachingProvider : CachingProvider
        {
            public RuntimeCachingProvider(IHostSettings hostSettings)
                : base(hostSettings)
            {
            }
        }
    }
}
