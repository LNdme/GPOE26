using User.Model;

namespace User.Service;

public static class RegistrationRules
{
    public static UserRole ResolveNewAccountRole(UserRole? requestedRole) => UserRole.Student;
}
