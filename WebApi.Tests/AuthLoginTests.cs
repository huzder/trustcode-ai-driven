using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using DataAccessLayer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WebApi.Auth;
using WebApi.Controllers;

namespace WebApi.Tests;

[TestClass]
public class AuthLoginTests
{
    private const string SeededEmail = "user001@club.test";
    private const string SeededPassword = "Password123!";

    [TestMethod]
    public async Task LoginWithSeededUserReturnsJwt()
    {
        using var factory = new ApiApplicationFactory();
        using var client = factory.CreateClient();

        var accessToken = await LoginAsSeededUserAsync(client);

        Assert.IsTrue(new JwtSecurityTokenHandler().CanReadToken(accessToken));
    }

    [TestMethod]
    public async Task LoginTokenAuthenticatesSchedule()
    {
        using var baseFactory = new ApiApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddControllers()
                .ConfigureApplicationPartManager(manager =>
                    manager.FeatureProviders.Add(new ScheduleAuthenticationFeatureProvider()))));
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var seededUser = await dbContext.Users.AsNoTracking().SingleAsync(user => user.Email == SeededEmail);
        Assert.AreEqual("user", seededUser.Role);

        using var anonymousResponse = await client.GetAsync("/schedule");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        var accessToken = await LoginAsSeededUserAsync(client);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/schedule");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(seededUser.Id, await response.Content.ReadFromJsonAsync<long>());
    }

    private static async Task<string> LoginAsSeededUserAsync(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync("/auth/login", new
        {
            email = SeededEmail,
            password = SeededPassword
        });

        Assert.IsTrue(response.IsSuccessStatusCode, $"POST /auth/login: {response.StatusCode}");
        var login = await response.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.IsNotNull(login);
        Assert.IsFalse(string.IsNullOrWhiteSpace(login.AccessToken));
        return login.AccessToken;
    }

    private sealed class ScheduleAuthenticationFeatureProvider : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(typeof(ScheduleAuthenticationController).GetTypeInfo());
    }

    // решение: тестовый GET /schedule заменяет отсутствующий маршрут расписания, чтобы проверить штатную JWT-авторизацию и извлечение ID из токена.
    [ApiController]
    [Authorize]
    [Route("schedule")]
    public sealed class ScheduleAuthenticationController : BaseApiController
    {
        [HttpGet]
        public IActionResult Get() => Ok(CurrentUserId);
    }
}
