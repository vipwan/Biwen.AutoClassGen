// Licensed to the Test Console App under one or more agreements.
// The Test Console App licenses this file to you under the MIT license. 
// See the LICENSE file in the project root for more information.13456789
// This is a test console App

using Biwen.AutoClassGen.TestConsole.Services2;
using Microsoft.AspNetCore.Mvc;

namespace Biwen.AutoClassGen.TestConsole.Endpoints;

/// <summary>
/// 演示路由参数、JSON 请求体和 AutoInject 注册的服务。
/// </summary>
[AutoEndpoint("/api/greetings", Tag = "Greetings")]
public static class GreetingEndpoints
{
    [HttpGet("{name}", Name = "GetGreeting")]
    public static IResult Get(string name, [FromServices] MyService service) =>
        Results.Ok(new { message = service.Hello(name) });

    [HttpPost]
    public static IResult Post([FromBody] GreetingRequest request, [FromServices] MyService service) =>
        string.IsNullOrWhiteSpace(request.Name)
            ? Results.BadRequest("Name 不能为空")
            : Results.Ok(new { message = service.Hello(request.Name) });
}

public sealed record GreetingRequest(string Name);
