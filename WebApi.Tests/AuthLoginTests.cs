using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DataAccessLayer;
using DataAccessLayer.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WebApi.Auth;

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
        using var factory = new ApiApplicationFactory();
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var seededUser = await dbContext.Users.AsNoTracking().SingleAsync(user => user.Email == SeededEmail);
        Assert.AreEqual("user", seededUser.Role);

        var startsAt = new DateTime(2097, 9, 22, 12, 0, 0, DateTimeKind.Utc);
        var room = new Room { Name = $"auth-{Guid.NewGuid():N}" };
        dbContext.Rooms.Add(room);
        await dbContext.SaveChangesAsync();
        var scheduled = new Class
        {
            RoomId = room.Id, Title = "Authentication fixture", StartsAt = startsAt,
            DurationMinutes = 60, Capacity = 8
        };
        dbContext.Classes.Add(scheduled);
        await dbContext.SaveChangesAsync();
        dbContext.Enrollments.Add(new Enrollment
        {
            ClassId = scheduled.Id, UserId = seededUser.Id, Seats = 2,
            Status = "active", CreatedAt = startsAt.AddDays(-1)
        });
        await dbContext.SaveChangesAsync();
        var path = $"/schedule?from=2097-09-22T12:00:00Z&to=2097-09-22T13:00:00Z&roomId={room.Id}";

        using var anonymousResponse = await client.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        var accessToken = await LoginAsSeededUserAsync(client);

        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var item = body.GetProperty("items").EnumerateArray().Single();
        Assert.AreEqual(scheduled.Id, item.GetProperty("classId").GetInt64());
        Assert.AreEqual(2L, item.GetProperty("mySeats").GetInt64());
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
}
