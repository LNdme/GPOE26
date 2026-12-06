using User.Model;
using User.Service;

namespace User.Tests;

public class RegistrationRulesTests
{
    [Theory]
    [InlineData(UserRole.Student)]
    [InlineData(UserRole.Teacher)]
    [InlineData(UserRole.Parent)]
    [InlineData((UserRole)99)]
    public void New_accounts_always_start_as_learners(UserRole requestedRole) =>
        Assert.Equal(UserRole.Student, RegistrationRules.ResolveNewAccountRole(requestedRole));

    [Fact]
    public void A_missing_requested_role_still_starts_as_a_learner() =>
        Assert.Equal(UserRole.Student, RegistrationRules.ResolveNewAccountRole(null));
}
