// Licensed to the Test Console App under one or more agreements.
// The Test Console App licenses this file to you under the MIT license. 
// See the LICENSE file in the project root for more information.13456789
// This is a test console App
// Test Console App UserQuery.cs 
// 2026-12-25 02:56:56  Biwen.AutoClassGen.TestConsole 万雅虎

using Biwen.AutoClassGen.TestConsole.Entitys;

namespace Biwen.AutoClassGen.TestConsole.Queries;

/// <summary>
/// 按姓名、年龄范围和邮箱筛选用户。
/// </summary>
[AutoQuery<User>]
public class UserQuery
{
    [QueryContains(nameof(User.FirstName))]
    public string? Name { get; set; }

    [QueryGreaterThanOrEqual(nameof(User.Age))]
    public int? MinAge { get; set; }

    [QueryLessThanOrEqual(nameof(User.Age))]
    public int? MaxAge { get; set; }

    [QueryEqual]
    public string? Email { get; set; }
}