using Classroom.Client;
using Classroom.Student;

var folder = Path.Combine("test-work", $"outbox-{Guid.NewGuid():N}");
var session = Guid.NewGuid().ToString("N");
var occurred = DateTimeOffset.UtcNow.AddSeconds(-45);
var visit = new Activity(Guid.NewGuid().ToString("N"), "web", "example.org", session, occurred);
var logout = new Activity(Guid.NewGuid().ToString("N"), "logout", null, session, occurred.AddSeconds(3));
var anonymous = new Activity(Guid.NewGuid().ToString("N"), "app", "notepad", null, occurred.AddSeconds(4));
using (var queue = new Outbox(folder))
{
    queue.Enqueue(visit);
    queue.Enqueue(visit);
    queue.Enqueue(logout);
    queue.Enqueue(anonymous);
}
using (var queue = new Outbox(folder))
{
    if (!queue.Read().SequenceEqual(new[] { visit, logout, anonymous }))
        throw new InvalidDataException("Outbox lost event identity, timestamps or order after reopen.");
    queue.Acknowledge([visit, logout]);
}
using (var queue = new Outbox(folder))
{
    if (!queue.Read().SequenceEqual(new[] { anonymous }))
        throw new InvalidDataException("Outbox did not retain the unacknowledged event.");
    queue.Acknowledge([anonymous]);
    if (queue.Read().Length != 0) throw new InvalidDataException("Outbox was not cleared.");
}
Console.WriteLine("PASS student SQLite outbox durability, original order, ID deduplication and acknowledgment");
