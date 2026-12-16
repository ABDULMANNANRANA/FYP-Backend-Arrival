using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Data;
using System.Security.Claims;
using TODOLISTAPI.Models;
using TODOLISTAPI.Services;

namespace TODOLISTAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class TaskController : ControllerBase
    {
        private readonly TodoSmartAlertsContext _context;

        public TaskController(TodoSmartAlertsContext context)
        {
            _context = context;
        }

        private int? GetCurrentUserId()
        {
            var claim =
                User.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? User.FindFirstValue("UserId");

            if (int.TryParse(claim, out int userId))
            {
                return userId;
            }

            return null;
        }

        [HttpPost("{id}/done")]
        public async Task<IActionResult> MarkDone(int id)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(t => t.Id == id);

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                bool canCompleteTask =
                    task.AssignedTo == userId.Value ||
                    (task.AssignedTo == null && task.CreatedBy == userId.Value);

                // A member mentioned on an unassigned normal group task may
                // run its demo trip and complete that task at simulated arrival.
                // Group-arrival completion remains creator-only and is still
                // guarded below by all required real/demo arrivals.
                if (!canCompleteTask && !task.IsGroupArrival && task.AssignedTo == null && task.GroupId != null)
                {
                    canCompleteTask = await _context.TaskMentions.AnyAsync(mention =>
                        mention.TaskId == task.Id && mention.MentionedUserId == userId.Value);
                }

                if (!canCompleteTask)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                await using var arrivalCompletionTransaction = task.IsGroupArrival
                    ? await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable)
                    : null;
                var completedUsingDemo = false;

                if (task.IsGroupArrival)
                {
                    var requiredCount = await _context.TaskRequiredMembers.CountAsync(m => m.TaskId == task.Id);
                    var arrivedCount = await _context.TaskRequiredMembers.CountAsync(m => m.TaskId == task.Id && m.HasArrived);
                    var demoTripExists = await _context.TaskDemoTrips.AnyAsync(d => d.TaskId == task.Id);
                    var demoArrivedCount = demoTripExists
                        ? await _context.TaskRequiredMembers.CountAsync(required =>
                            required.TaskId == task.Id &&
                            _context.TaskDemoTripMembers.Any(simulated =>
                                simulated.TaskId == task.Id &&
                                simulated.UserId == required.UserId &&
                                simulated.HasArrived))
                        : 0;
                    var allRealMembersArrived = requiredCount > 0 && arrivedCount == requiredCount;
                    var allDemoMembersArrived = demoTripExists && requiredCount > 0 && demoArrivedCount == requiredCount;
                    completedUsingDemo = !allRealMembersArrived && allDemoMembersArrived;

                    if (!allRealMembersArrived && !allDemoMembersArrived)
                    {
                        return Conflict(new
                        {
                            success = false,
                            message = "This arrival task can only be marked Done after every required member has arrived in the real trip or the demo trip.",
                            data = new { arrivedCount, demoArrivedCount, requiredCount }
                        });
                    }

                }

                if (task.Status == "Done")
                {
                    return Ok(new
                    {
                        success = true,
                        message = "Task is already marked as done.",
                        taskId = task.Id,
                        status = task.Status
                    });
                }

                task.Status = "Done";
                task.UpdatedAt = DateTime.Now;
                if (task.IsGroupArrival)
                {
                    await _context.TaskDemoTrips.Where(d => d.TaskId == task.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(d => d.IsRunning, false));
                }

                var doneBy = await _context.Users
                    .FirstOrDefaultAsync(u => u.Id == userId.Value);

                var doneByName = doneBy != null
                    ? ($"{doneBy.FirstName} {doneBy.LastName}").Trim()
                    : "Someone";

                var doneReceivers = new List<int>();

                if (task.GroupId != null)
                {
                    doneReceivers = await _context.GroupMembers
                        .Where(m =>
                            m.GroupId == task.GroupId.Value &&
                            m.UserId != null &&
                            m.UserId != userId.Value)
                        .Select(m => m.UserId!.Value)
                        .Distinct()
                        .ToListAsync();
                }
                else
                {
                    int? otherParty =
                        task.CreatedBy != userId.Value
                            ? task.CreatedBy
                            : task.AssignedTo;

                    if (
                        otherParty != null &&
                        otherParty != userId.Value)
                    {
                        doneReceivers.Add(otherParty.Value);
                    }
                }

                var forwardedDelivery = await _context.ForwardedTasks
                    .Where(f =>
                        f.OriginalTaskId == task.Id &&
                        f.ForwardedTo == userId.Value)
                    .OrderByDescending(f => f.ForwardedAt)
                    .FirstOrDefaultAsync();

                int? originalTaskIdForForwarder = null;

                if (forwardedDelivery != null)
                {

                    originalTaskIdForForwarder = await _context.ForwardedTasks
                        .Where(f =>
                            f.ForwardedBy == forwardedDelivery.ForwardedBy &&
                            f.ForwardedTo == forwardedDelivery.ForwardedTo &&
                            f.Id < forwardedDelivery.Id &&
                            f.OriginalTaskId != task.Id)
                        .OrderByDescending(f => f.Id)
                        .Select(f => (int?)f.OriginalTaskId)
                        .FirstOrDefaultAsync();

                    if (
                        forwardedDelivery.ForwardedBy != userId.Value &&
                        !doneReceivers.Contains(forwardedDelivery.ForwardedBy))
                    {
                        doneReceivers.Add(forwardedDelivery.ForwardedBy);
                    }
                }

                if (doneReceivers.Count == 0)
                {
                    doneReceivers.Add(userId.Value);
                }

                foreach (var receiverId in doneReceivers)
                {

                    bool receiverIsForwarder =
                        forwardedDelivery != null &&
                        receiverId == forwardedDelivery.ForwardedBy &&
                        receiverId != userId.Value;

                    _context.Notifications.Add(new Notification
                    {
                        TaskId = receiverIsForwarder && originalTaskIdForForwarder.HasValue
                            ? originalTaskIdForForwarder.Value
                            : task.Id,
                        UserId = receiverId,
                        SenderId = userId.Value,
                        Type = "TaskDone",
                        Message = receiverId == userId.Value
                            ? $"You completed the task \"{task.Title}\"."
                            : $"{doneByName} completed the task \"{task.Title}\".",
                        IsRead = false,
                        SentAt = DateTime.Now
                    });
                }

                await _context.SaveChangesAsync();

                if (forwardedDelivery != null)
                {
                    await PropagateForwardedCompletionAsync(task, forwardedDelivery);
                }

                if (arrivalCompletionTransaction != null)
                {
                    await arrivalCompletionTransaction.CommitAsync();
                }

                return Ok(new
                {
                    success = true,
                    message = "Task marked as done successfully.",
                    taskId = task.Id,
                    status = task.Status,
                    completedUsingDemo
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An internal server error occurred."
                });
            }
        }

        /// <summary>
        /// Walks back through a chain of forwarded copies after a copy is
        /// completed. A sender's task is completed only when every direct
        /// copy has completed; once that parent is complete, the same rule
        /// is checked for its own sender.
        /// </summary>
        private async System.Threading.Tasks.Task PropagateForwardedCompletionAsync(
            Models.Task completedCopy,
            ForwardedTask completedCopyDelivery)
        {
            var currentCopy = completedCopy;
            var currentDelivery = completedCopyDelivery;
            var visitedTaskIds = new HashSet<int> { completedCopy.Id };

            while (true)
            {
                var parentDelivery = await _context.ForwardedTasks
                    .Where(delivery =>
                        delivery.ForwardedBy == currentDelivery.ForwardedBy &&
                        delivery.ForwardedTo == currentDelivery.ForwardedTo &&
                        delivery.Id < currentDelivery.Id &&
                        delivery.OriginalTaskId != currentCopy.Id)
                    .OrderByDescending(delivery => delivery.Id)
                    .FirstOrDefaultAsync();

                if (parentDelivery == null)
                {
                    return;
                }

                var parentTask = await _context.Tasks
                    .FirstOrDefaultAsync(candidate => candidate.Id == parentDelivery.OriginalTaskId);

                if (parentTask == null || parentTask.IsGroupArrival || !visitedTaskIds.Add(parentTask.Id))
                {
                    return;
                }

                // The copy's Done status is saved before this method runs, so
                // this count reflects concurrent completions as well as this one.
                var pendingCopyCount = await _context.ForwardedTasks
                    .Where(delivery =>
                        delivery.OriginalTaskId == parentTask.Id &&
                        delivery.ForwardedBy == currentDelivery.ForwardedBy)
                    .CountAsync(parentDeliveryRow => !_context.ForwardedTasks.Any(copyDelivery =>
                        copyDelivery.ForwardedBy == parentDeliveryRow.ForwardedBy &&
                        copyDelivery.ForwardedTo == parentDeliveryRow.ForwardedTo &&
                        copyDelivery.Id > parentDeliveryRow.Id &&
                        _context.Tasks.Any(copyTask =>
                            copyTask.Id == copyDelivery.OriginalTaskId &&
                            copyTask.CreatedBy == parentDeliveryRow.ForwardedTo &&
                            copyTask.AssignedTo == parentDeliveryRow.ForwardedTo &&
                            copyTask.Status == "Done")));

                if (pendingCopyCount > 0)
                {
                    return;
                }

                if (!string.Equals(parentTask.Status, "Done", StringComparison.OrdinalIgnoreCase))
                {
                    parentTask.Status = "Done";
                    parentTask.UpdatedAt = DateTime.Now;
                    await _context.SaveChangesAsync();
                }

                currentCopy = parentTask;
                currentDelivery = await _context.ForwardedTasks
                    .Where(delivery =>
                        delivery.OriginalTaskId == currentCopy.Id &&
                        delivery.ForwardedTo == currentCopy.CreatedBy)
                    .OrderByDescending(delivery => delivery.Id)
                    .FirstOrDefaultAsync();

                if (currentDelivery == null)
                {
                    return;
                }
            }
        }

        [HttpGet("groups")]
        public async Task<IActionResult> GetGroups()
        {
            try
            {

                var userId = GetCurrentUserId();
                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                // Temporary members disappear from every list the moment
                // their 24 hours are up, including the badge count on the
                // groups screen.
                var utcNow = TemporaryMembers.NowUtc();

                var groups = await _context.GroupsUsers
                    .Where(g => g.CreatedBy == userId.Value ||
                                g.GroupMembers.Any(m => m.UserId == userId.Value))
                    .Include(g => g.GroupMembers)
                    .ThenInclude(m => m.User)
                    .Select(g => new
                    {
                        id = g.Id,
                        name = g.Name,
                        createdBy = g.CreatedBy,
                        createdAt = g.CreatedAt,
                        memberCount = g.GroupMembers.Count(m =>
                            !m.IsTemporary ||
                            (m.ExpiresAtUtc != null && m.ExpiresAtUtc > utcNow)),
                        members = g.GroupMembers
                        .Where(m =>
                            !m.IsTemporary ||
                            (m.ExpiresAtUtc != null && m.ExpiresAtUtc > utcNow))
                        .Select(m => new
                        {
                            id = m.Id,
                            displayName = m.User != null
                                ? (!string.IsNullOrWhiteSpace(m.Name)
                                    ? m.Name
                                    : ((m.User.FirstName ?? "") + " " + (m.User.LastName ?? "")).Trim())
                                : m.Name,
                            name = m.User != null
                                ? (!string.IsNullOrWhiteSpace(m.Name)
                                    ? m.Name
                                    : ((m.User.FirstName ?? "") + " " + (m.User.LastName ?? "")).Trim())
                                : m.Name,
                            phone = m.User != null ? m.User.PhoneNumber : m.Phone,
                            role = m.Role,
                            userId = m.UserId,
                            isRegistered = m.UserId != null,
                            isTemporary = m.IsTemporary,
                            expiresAtUtc = m.ExpiresAtUtc
                        }).ToList()
                    })
                    .ToListAsync();

                return Ok(new { success = true, message = "Groups loaded successfully.", data = groups });
            }
            catch (Exception)
            {
                return StatusCode(500, new { success = false, message = "Failed to load groups." });
            }
        }

        [HttpGet("group")]
        public async Task<IActionResult> GetGroupTasks([FromQuery] string? tab, [FromQuery] bool isTimeBased, [FromQuery] int groupId)
        {
            try
            {

                var userId = GetCurrentUserId();
                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                bool canSeeGroup = await _context.GroupsUsers.AnyAsync(g =>
                    g.Id == groupId &&
                    (g.CreatedBy == userId.Value ||
                     g.GroupMembers.Any(m => m.UserId == userId.Value)));
                if (!canSeeGroup)
                {
                    return NotFound(new { success = false, message = "Group not found." });
                }

                var today = DateOnly.FromDateTime(DateTime.Today);

                IQueryable<Models.Task> query = _context.Tasks
                    .AsNoTracking()
                    .Where(x =>
                        x.GroupId == groupId &&
                        x.IsTimeBased == isTimeBased &&
                        x.Status != "Done" &&
                        x.Status != "Cancelled");

                switch ((tab ?? "").ToLower())
                {
                    case "today":

                        query = query.Where(x =>
                            x.DueDate == today);

                        break;

                    case "pending":

                        query = query.Where(x =>
                            x.Status == "Pending" ||
                            x.Status == "Snoozed");

                        break;

                    case "upcoming":

                        query = query.Where(x =>
                            x.DueDate > today);

                        break;
                }

                var tasks = await query
                    .OrderBy(x => x.DueDate)
                    .ThenBy(x => x.DueTime)
                    .Select(x => new
                    {
                        id = x.Id,
                        title = x.Title,
                        description = x.Description,
                        dueDate = x.DueDate,
                        dueTime = x.DueTime,
                        isTimeBased = x.IsTimeBased,
                        isCompleted = x.Status == "Done",
                        status = x.Status,
                        groupId = x.GroupId,
                        createdBy = x.CreatedBy,
                        assignedTo = x.AssignedTo,
                        createdAt = x.CreatedAt,
                        updatedAt = x.UpdatedAt
                    })
                    .ToListAsync();

                return Ok(new
                {
                    success = true,
                    message = "Group tasks fetched successfully.",
                    data = tasks
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An internal server error occurred."
                });
            }
        }

        [HttpGet("personal")]
        public async Task<IActionResult> GetPersonalTasks(
            [FromQuery] string? tab,
            [FromQuery] bool isTimeBased)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var today = DateOnly.FromDateTime(DateTime.Today);

                IQueryable<Models.Task> query = _context.Tasks
                    .AsNoTracking()
                    .Where(t =>
                        t.GroupId == null &&
                        t.IsTimeBased == isTimeBased &&
                        (
                            t.AssignedTo == userId.Value ||
                            (
                                t.AssignedTo == null &&
                                t.CreatedBy == userId.Value
                            )
                        ) &&
                        t.Status != "Done" &&
                        t.Status != "Cancelled" &&
                        t.Status != "Ignored");

                switch ((tab ?? "").ToLower())
                {
                    case "today":

                        query = query.Where(t =>
                            t.DueDate == today);

                        break;

                    case "pending":

                        query = query.Where(t =>
                            t.Status == "Pending" ||
                            t.Status == "Snoozed");

                        break;

                    case "upcoming":

                        query = query.Where(t =>
                            t.DueDate > today);

                        break;

                    case "":

                        break;
                }

                var tasks = await query
                    .OrderBy(t => t.DueDate)
                    .ThenBy(t => t.DueTime)
                    .Select(t => new
                    {
                        id = t.Id,

                        title = t.Title,

                        description = t.Description,

                        dueDate = t.DueDate,

                        dueTime = t.DueTime,

                        isTimeBased = t.IsTimeBased,

                        status = t.Status,

                        isCompleted = false,

                        groupId = t.GroupId,

                        latitude = t.Latitude,

                        longitude = t.Longitude,

                        geofenceRadiusMeters = t.GeofenceRadiusMeters,

                        geofenceEnabled = t.GeofenceEnabled,

                        isForwarded = _context.ForwardedTasks.Any(f =>
                            f.OriginalTaskId == t.Id &&
                            f.ForwardedTo == userId.Value),

                        forwardedByUserId = _context.ForwardedTasks
                            .Where(f =>
                                f.OriginalTaskId == t.Id &&
                                f.ForwardedTo == userId.Value)
                            .OrderByDescending(f => f.ForwardedAt)
                            .Select(f => (int?)f.ForwardedBy)
                            .FirstOrDefault(),

                        forwardedByName = _context.ForwardedTasks
                            .Where(f =>
                                f.OriginalTaskId == t.Id &&
                                f.ForwardedTo == userId.Value)
                            .OrderByDescending(f => f.ForwardedAt)
                            .Select(f => ((f.ForwardedByNavigation.FirstName ?? "") + " " +
                                           (f.ForwardedByNavigation.LastName ?? "")).Trim())
                            .FirstOrDefault(),

                        forwardedAt = _context.ForwardedTasks
                            .Where(f =>
                                f.OriginalTaskId == t.Id &&
                                f.ForwardedTo == userId.Value)
                            .OrderByDescending(f => f.ForwardedAt)
                            .Select(f => (DateTime?)f.ForwardedAt)
                            .FirstOrDefault(),

                        hasForwards = _context.ForwardedTasks.Any(f =>
                            f.OriginalTaskId == t.Id &&
                            f.ForwardedBy == userId.Value),

                        forwardedToCount = _context.ForwardedTasks
                            .Count(f =>
                                f.OriginalTaskId == t.Id &&
                                f.ForwardedBy == userId.Value),

                        forwardedDoneCount = _context.ForwardedTasks
                            .Count(f =>
                                f.OriginalTaskId == t.Id &&
                                f.ForwardedBy == userId.Value &&
                                _context.ForwardedTasks.Any(d =>
                                    d.ForwardedBy == userId.Value &&
                                    d.ForwardedTo == f.ForwardedTo &&
                                    d.Id > f.Id &&
                                    _context.Tasks.Any(ct =>
                                        ct.Id == d.OriginalTaskId &&
                                        ct.CreatedBy == f.ForwardedTo &&
                                        ct.AssignedTo == f.ForwardedTo &&
                                        ct.Status == "Done"))),

                        forwardedIgnoredCount = _context.ForwardedTasks
                            .Count(f =>
                                f.OriginalTaskId == t.Id &&
                                f.ForwardedBy == userId.Value &&
                                _context.ForwardedTasks.Any(d =>
                                    d.ForwardedBy == userId.Value &&
                                    d.ForwardedTo == f.ForwardedTo &&
                                    d.Id > f.Id &&
                                    _context.Tasks.Any(ct =>
                                        ct.Id == d.OriginalTaskId &&
                                        ct.CreatedBy == f.ForwardedTo &&
                                        ct.AssignedTo == f.ForwardedTo &&
                                        ct.Status == "Ignored")))
                    })
                    .ToListAsync();

                return Ok(new
                {
                    success = true,
                    message = "Personal dashboard tasks fetched successfully.",
                    count = tasks.Count,
                    data = tasks
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to fetch personal dashboard tasks.",
                    error = "An internal server error occurred."
                });
            }
        }

        [HttpGet("task/{id}")]
        public async Task<IActionResult> GetTaskById(int id)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var task = await _context.Tasks
                    .AsNoTracking()
                    .Where(t => t.Id == id)
                    .Select(t => new
                    {
                        t.Id,
                        t.Title,
                        t.Description,
                        t.IsTimeBased,
                        t.DueDate,
                        t.DueTime,
                        t.GroupId,

                        GroupName =
                            t.Group != null
                                ? t.Group.Name
                                : null,

                        t.CreatedBy,

                        CreatedByName =
                            ((t.CreatedByNavigation.FirstName ?? "") + " " +
                             (t.CreatedByNavigation.LastName ?? "")).Trim(),

                        t.AssignedTo,

                        AssignedToName =
                            t.AssignedToNavigation != null
                                ? ((t.AssignedToNavigation.FirstName ?? "") + " " +
                                   (t.AssignedToNavigation.LastName ?? "")).Trim()
                                : null,

                        t.Status,
                        t.Latitude,
                        t.Longitude,
                        t.GeofenceRadiusMeters,
                        t.GeofenceEnabled,
                        t.IsGroupArrival,
                        t.GroupArrivalStatus,
                        t.DestinationName,
                        t.DestinationAddress,
                        t.ArrivalNotified,
                        t.CreatedAt,
                        t.UpdatedAt
                    })
                    .FirstOrDefaultAsync();

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                bool allowed =
                    task.CreatedBy == userId.Value ||
                    task.AssignedTo == userId.Value ||
                    (
                        task.GroupId != null &&
                        await _context.GroupMembers.AnyAsync(m =>
                            m.GroupId == task.GroupId &&
                            m.UserId == userId.Value)
                    );

                if (!allowed)
                {
                    return Forbid();
                }

                var mentions = await (
                    from mention in _context.TaskMentions.AsNoTracking()
                    join member in _context.Users.AsNoTracking()
                        on mention.MentionedUserId equals member.Id
                    where mention.TaskId == task.Id
                    select new
                    {
                        mentionedUserId = mention.MentionedUserId,
                        mentionedUserName = ((member.FirstName ?? "") + " " + (member.LastName ?? "")).Trim()
                    }
                ).ToListAsync();

                var requiredMemberCount = task.IsGroupArrival
                    ? await _context.TaskRequiredMembers.CountAsync(m => m.TaskId == task.Id)
                    : 0;
                var arrivedMemberCount = task.IsGroupArrival
                    ? await _context.TaskRequiredMembers.CountAsync(m => m.TaskId == task.Id && m.HasArrived)
                    : 0;

                bool isTimeBased =
                    task.IsTimeBased &&
                    task.DueTime.HasValue;

                bool hasPlace =
                    task.Latitude != null &&
                    task.Longitude != null;

                return Ok(new
                {
                    success = true,
                    message = "Task fetched successfully.",
                    data = new
                    {
                        id = task.Id,
                        title = task.Title,
                        description = task.Description,

                        isTimeBased = isTimeBased,
                        isLocationBased = hasPlace,

                        isCompleted =
                            string.Equals(
                                task.Status,
                                "Done",
                                StringComparison.OrdinalIgnoreCase),

                        status = task.Status,

                        dueDate = task.DueDate,
                        dueTime = task.DueTime,

                        groupId = task.GroupId,
                        groupName = task.GroupName,

                        createdBy = task.CreatedBy,
                        createdByName = task.CreatedByName,

                        assignedTo = task.AssignedTo,
                        assignedToName = task.AssignedToName,
                        mentions,

                        latitude = task.Latitude,
                        longitude = task.Longitude,
                        geofenceRadiusMeters = task.GeofenceRadiusMeters,
                        geofenceEnabled = task.GeofenceEnabled,
                        isGroupArrival = task.IsGroupArrival,
                        groupArrivalStatus = task.GroupArrivalStatus,
                        destinationName = task.DestinationName,
                        destinationAddress = task.DestinationAddress,
                        arrivalNotified = task.ArrivalNotified,
                        requiredMemberCount,
                        arrivedMemberCount,

                        isForwarded = _context.ForwardedTasks.Any(f =>
                            f.OriginalTaskId == task.Id &&
                            f.ForwardedTo == userId.Value),

                        forwardedByUserId = _context.ForwardedTasks
                            .Where(f =>
                                f.OriginalTaskId == task.Id &&
                                f.ForwardedTo == userId.Value)
                            .OrderByDescending(f => f.ForwardedAt)
                            .Select(f => (int?)f.ForwardedBy)
                            .FirstOrDefault(),

                        forwardedByName = _context.ForwardedTasks
                            .Where(f =>
                                f.OriginalTaskId == task.Id &&
                                f.ForwardedTo == userId.Value)
                            .OrderByDescending(f => f.ForwardedAt)
                            .Select(f => ((f.ForwardedByNavigation.FirstName ?? "") + " " +
                                           (f.ForwardedByNavigation.LastName ?? "")).Trim())
                            .FirstOrDefault(),

                        forwardedAt = _context.ForwardedTasks
                            .Where(f =>
                                f.OriginalTaskId == task.Id &&
                                f.ForwardedTo == userId.Value)
                            .OrderByDescending(f => f.ForwardedAt)
                            .Select(f => (DateTime?)f.ForwardedAt)
                            .FirstOrDefault(),

                        createdAt = task.CreatedAt,
                        updatedAt = task.UpdatedAt
                    }
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("GetTaskById Error: " + ex.Message);

                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to fetch task."
                });
            }
        }

        [HttpDelete("task/{id}")]
        public async Task<IActionResult> DeleteTask(int id)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(t =>
                        t.Id == id &&
                        (t.AssignedTo == userId.Value || t.CreatedBy == userId.Value));

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                _context.Tasks.Remove(task);

                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message = "Task deleted successfully.",
                    taskId = id
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An internal server error occurred."
                });
            }
        }

        [HttpDelete("group/{id}")]
        public async Task<IActionResult> DeleteGroup(int id)
        {
            try
            {

                var userId = GetCurrentUserId();
                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                var group = await _context.GroupsUsers
                    .Include(g => g.Tasks)
                    .Include(g => g.GroupMembers)
                    .FirstOrDefaultAsync(g => g.Id == id);

                if (group == null)
                {
                    return NotFound(new { success = false, message = "Group not found." });
                }

                if (group.CreatedBy != userId.Value)
                {
                    return Forbid();
                }

                if (group.Tasks != null && group.Tasks.Any())
                {
                    _context.Tasks.RemoveRange(group.Tasks);
                }

                if (group.GroupMembers != null && group.GroupMembers.Any())
                {
                    _context.GroupMembers.RemoveRange(group.GroupMembers);
                }

                _context.GroupsUsers.Remove(group);
                await _context.SaveChangesAsync();

                return Ok(new { success = true, message = "Group deleted successfully.", groupId = id });
            }
            catch (Exception)
            {
                return StatusCode(500, new { success = false, message = "Failed to delete group." });
            }
        }

        [HttpPost("{id}/snooze")]
        public async Task<IActionResult> SnoozeTask(
            int id,
            [FromBody] SnoozeTaskRequest request)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                if (request == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Request body is required."
                    });
                }

                if (request.MinutesToSnooze < 1 ||
                    request.MinutesToSnooze > 1440)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "MinutesToSnooze must be between 1 and 1440."
                    });
                }

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(x =>
                        x.Id == id &&
                        (
                            x.AssignedTo == userId.Value ||
                            (
                                x.AssignedTo == null &&
                                x.CreatedBy == userId.Value
                            )
                        ));

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                if (task.Status == "Done")
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Completed task cannot be snoozed."
                    });
                }

                if (task.DueDate == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Task has no due date."
                    });
                }

                DateTime wakeTime =
                    DateTime.Now.AddMinutes(request.MinutesToSnooze);

                var snoozeLog = new SnoozeLog
                {
                    TaskId = task.Id,
                    UserId = userId.Value,
                    SnoozedAt = DateTime.Now,
                    WakeAt = wakeTime
                };

                _context.SnoozeLogs.Add(snoozeLog);

                task.UpdatedAt = DateTime.Now;

                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message =
                        $"Task snoozed for {request.MinutesToSnooze} minutes.",
                    taskId = task.Id,
                    wakeAt = wakeTime,
                    dueDate = task.DueDate,
                    dueTime = task.DueTime,
                    status = task.Status
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An internal server error occurred."
                });
            }
        }

        [HttpGet("clashes")]
        public async Task<IActionResult> GetClashes()
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var tasks = await _context.Tasks
                    .AsNoTracking()
                    .Include(t => t.Group)
                    .Where(t =>
                        (
                            t.AssignedTo == userId.Value ||
                            (
                                t.AssignedTo == null &&
                                t.CreatedBy == userId.Value
                            )
                        ) &&
                        t.Status != "Done" &&
                        t.Status != "Cancelled" &&
                        t.DueDate != null &&
                        t.DueTime != null &&
                        t.IsTimeBased)
                    .OrderBy(t => t.DueDate)
                    .ThenBy(t => t.DueTime)
                    .ToListAsync();

                var clashGroups = tasks
                    .GroupBy(t => new
                    {
                        t.DueDate,
                        t.DueTime
                    })
                    .Where(g => g.Count() > 1)
                    .ToList();

                var result = clashGroups.Select(g => new
                {
                    dueDate = g.Key.DueDate,
                    dueTime = g.Key.DueTime,

                    tasks = g.Select(t => new
                    {
                        id = t.Id,
                        title = t.Title,
                        dueDate = t.DueDate,
                        dueTime = t.DueTime,
                        groupName =
                            t.Group != null
                                ? t.Group.Name
                                : null
                    })
                });

                return Ok(new
                {
                    success = true,
                    data = result
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An internal server error occurred."
                });
            }
        }

        [HttpGet("geofences")]
        public async Task<IActionResult> GetGeofences()
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var geofences = await _context.Tasks
                    .AsNoTracking()
                    .Include(t => t.Group)
                    .Where(t =>
                        (
                            t.AssignedTo == userId.Value ||
                            (
                                t.AssignedTo == null &&
                                t.CreatedBy == userId.Value
                            )
                        ) &&
                        t.Status != "Done" &&
                        t.Status != "Cancelled" &&
                        !t.IsGroupArrival &&
                        t.GeofenceEnabled &&
                        t.Latitude != null &&
                        t.Longitude != null)
                    .OrderBy(t => t.DueDate)
                    .ThenBy(t => t.DueTime)
                    .Select(t => new
                    {
                        id = t.Id,

                        title = t.Title,

                        description = t.Description,

                        latitude = t.Latitude,

                        longitude = t.Longitude,

                        geofenceRadiusMeters = t.GeofenceRadiusMeters,

                        status = t.Status,

                        dueDate = t.DueDate,

                        dueTime = t.DueTime,

                        isTimeBased = t.IsTimeBased,

                        groupName =
                            t.Group != null
                                ? t.Group.Name
                                : null
                    })
                    .ToListAsync();

                return Ok(new
                {
                    success = true,

                    message = "Geofence targets loaded successfully.",

                    count = geofences.Count,

                    data = geofences
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("GetGeofences Error: " + ex.Message);

                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to load geofence targets."
                });
            }
        }

        [HttpGet("history")]
        public async Task<IActionResult> GetTaskHistory(
         [FromQuery] bool isTimeBased,
         [FromQuery] bool? locationBased)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var memberGroupIds = _context.GroupMembers
                    .Where(gm => gm.UserId == userId.Value)
                    .Select(gm => (int?)gm.GroupId);

                var createdGroupIds = _context.GroupsUsers
                    .Where(g => g.CreatedBy == userId.Value)
                    .Select(g => (int?)g.Id);

                var baseQuery = _context.Tasks
                    .AsNoTracking()
                    .Where(t =>
                        t.AssignedTo == userId.Value ||
                        (
                            t.AssignedTo == null &&
                            t.CreatedBy == userId.Value
                        ) ||
                        (
                            t.GroupId != null &&
                            (memberGroupIds.Contains(t.GroupId) ||
                             createdGroupIds.Contains(t.GroupId))
                        ));

                if (isTimeBased)
                {

                    baseQuery = baseQuery.Where(t =>
                        t.IsTimeBased == true);
                }
                else if (locationBased == true)
                {

                    baseQuery = baseQuery.Where(t =>
                        t.IsTimeBased == false &&
                        t.Latitude != null &&
                        t.Longitude != null);
                }
                else if (locationBased == false)
                {

                    baseQuery = baseQuery.Where(t =>
                        t.IsTimeBased == false &&
                        t.Latitude == null &&
                        t.Longitude == null);
                }
                else
                {

                    baseQuery = baseQuery.Where(t =>
                        t.IsTimeBased == false);
                }

                var doneTasks = await baseQuery
                    .Where(t =>
                        t.Status == "Done")
                    .OrderByDescending(t => t.DueDate)
                    .ThenByDescending(t => t.DueTime)
                    .Select(t => new
                    {
                        id = t.Id,
                        title = t.Title,
                        description = t.Description,
                        dueDate = t.DueDate,
                        dueTime = t.DueTime,
                        isTimeBased = t.IsTimeBased,
                        status = t.Status,
                        isCompleted = true,
                        groupId = t.GroupId,

                        isLocationBased =
                            t.Latitude != null &&
                            t.Longitude != null,

                        latitude = t.Latitude,
                        longitude = t.Longitude,
                        geofenceRadiusMeters = t.GeofenceRadiusMeters,
                        geofenceEnabled = t.GeofenceEnabled,

                        isForwarded = _context.ForwardedTasks.Any(f =>
                            f.OriginalTaskId == t.Id &&
                            f.ForwardedTo == userId.Value),

                        forwardedByName = _context.ForwardedTasks
                            .Where(f =>
                                f.OriginalTaskId == t.Id &&
                                f.ForwardedTo == userId.Value)
                            .OrderByDescending(f => f.ForwardedAt)
                            .Select(f => ((f.ForwardedByNavigation.FirstName ?? "") + " " +
                                           (f.ForwardedByNavigation.LastName ?? "")).Trim())
                            .FirstOrDefault(),

                        forwardedAt = _context.ForwardedTasks
                            .Where(f =>
                                f.OriginalTaskId == t.Id &&
                                f.ForwardedTo == userId.Value)
                            .OrderByDescending(f => f.ForwardedAt)
                            .Select(f => (DateTime?)f.ForwardedAt)
                            .FirstOrDefault()
                    })
                    .ToListAsync();

                return Ok(new
                {
                    success = true,
                    message = "Completed task history fetched successfully.",

                    data = new
                    {
                        pending = Array.Empty<object>(),
                        done = doneTasks,
                        upcoming = Array.Empty<object>()
                    },

                    counts = new
                    {
                        pending = 0,
                        done = doneTasks.Count,
                        upcoming = 0
                    }
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to fetch task history.",
                    error = "An internal server error occurred."
                });
            }
        }

        [HttpPost("{id}/pick")]
        public async Task<IActionResult> PickTask(int id)
        {
            try
            {
                var userIdClaim = User.FindFirst("UserId")?.Value;

                if (string.IsNullOrEmpty(userIdClaim))
                    return Unauthorized(new { message = "User not authenticated." });

                if (!int.TryParse(userIdClaim, out int userId))
                    return Unauthorized(new { message = "Invalid user ID." });

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(t => t.Id == id);

                if (task == null)
                    return NotFound(new { message = "Task not found." });

                if (!task.GroupId.HasValue)
                    return BadRequest(new { message = "This is not a group task." });

                if (task.IsGroupArrival)
                    return BadRequest(new { message = "Arrival tasks cannot be picked by one member. Use the group arrival screen to check in." });

                if (task.Status != "Pending")
                    return BadRequest(new
                    {
                        message = "This task is no longer available."
                    });

                var member = await _context.GroupMembers
                    .FirstOrDefaultAsync(m =>
                        m.GroupId == task.GroupId.Value &&
                        m.UserId == userId);

                if (member == null)
                    return Forbid();

                var user = await _context.Users
                    .FirstOrDefaultAsync(u => u.Id == userId);

                if (user == null)
                    return Unauthorized();

                task.AssignedTo = userId;

                var userName = $"{user.FirstName} {user.LastName}".Trim();

                var groupMemberUserIds = await _context.GroupMembers
                    .Where(m =>
                        m.GroupId == task.GroupId.Value &&
                        m.UserId != null &&
                        m.UserId != userId)
                    .Select(m => m.UserId!.Value)
                    .Distinct()
                    .ToListAsync();

                foreach (var receiverId in groupMemberUserIds)
                {
                    _context.Notifications.Add(new Notification
                    {
                        TaskId = task.Id,
                        UserId = receiverId,
                        SenderId = userId,
                        Type = "TaskPicked",
                        Message = $"{userName} picked the task \"{task.Title}\".",
                        IsRead = false,
                        SentAt = DateTime.Now
                    });
                }

                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message = "Task picked successfully.",
                    taskId = task.Id,
                    assignedTo = userId,
                    assignedToName = userName
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    message = "Error while picking task.",
                    error = "An internal server error occurred."
                });
            }
        }

        [HttpPost("{id}/ignore")]
        public async Task<IActionResult> IgnoreTask(int id)
        {
            try
            {
                var userIdClaim = User.FindFirst("UserId")?.Value;

                if (string.IsNullOrEmpty(userIdClaim))
                    return Unauthorized(new { message = "User not authenticated." });

                if (!int.TryParse(userIdClaim, out int userId))
                    return Unauthorized(new { message = "Invalid user ID." });

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(t => t.Id == id);

                if (task == null)
                    return NotFound(new { message = "Task not found." });

                if (!task.GroupId.HasValue)
                {
                    if (task.AssignedTo != userId &&
                        task.CreatedBy != userId)
                    {
                        return Forbid();
                    }
                }
                else
                {
                    var member = await _context.GroupMembers
                        .FirstOrDefaultAsync(m =>
                            m.GroupId == task.GroupId.Value &&
                            m.UserId == userId);

                    if (member == null)
                        return Forbid();
                }

                var user = await _context.Users
                    .FirstOrDefaultAsync(u => u.Id == userId);

                if (user == null)
                    return Unauthorized();

                var userName = $"{user.FirstName} {user.LastName}".Trim();

                var receiverIds = new List<int>();
                int? originalTaskIdForForwarder = null;
                int? forwarderId = null;

                if (task.GroupId.HasValue)
                {

                    receiverIds = await _context.GroupMembers
                        .Where(m =>
                            m.GroupId == task.GroupId.Value &&
                            m.UserId != null &&
                            m.UserId != userId)
                        .Select(m => m.UserId!.Value)
                        .Distinct()
                        .ToListAsync();
                }
                else
                {

                    var forwardedDelivery = await _context.ForwardedTasks
                        .Where(f =>
                            f.OriginalTaskId == task.Id &&
                            f.ForwardedTo == userId)
                        .OrderByDescending(f => f.ForwardedAt)
                        .FirstOrDefaultAsync();

                    if (forwardedDelivery != null)
                    {
                        forwarderId = forwardedDelivery.ForwardedBy;

                        originalTaskIdForForwarder = await _context.ForwardedTasks
                            .Where(f =>
                                f.ForwardedBy == forwardedDelivery.ForwardedBy &&
                                f.ForwardedTo == forwardedDelivery.ForwardedTo &&
                                f.Id < forwardedDelivery.Id &&
                                f.OriginalTaskId != task.Id)
                            .OrderByDescending(f => f.Id)
                            .Select(f => (int?)f.OriginalTaskId)
                            .FirstOrDefaultAsync();

                        if (forwardedDelivery.ForwardedBy != userId)
                        {
                            receiverIds.Add(forwardedDelivery.ForwardedBy);
                        }
                    }
                }

                foreach (var receiverId in receiverIds)
                {
                    bool receiverIsForwarder =
                        forwarderId.HasValue &&
                        receiverId == forwarderId.Value &&
                        receiverId != userId;

                    _context.Notifications.Add(new Notification
                    {
                        TaskId = receiverIsForwarder && originalTaskIdForForwarder.HasValue
                            ? originalTaskIdForForwarder.Value
                            : task.Id,
                        UserId = receiverId,
                        SenderId = userId,
                        Type = "TaskIgnored",
                        Message = $"{userName} ignored the task \"{task.Title}\".",
                        IsRead = false,
                        SentAt = DateTime.Now
                    });
                }

                if (!task.GroupId.HasValue)
                {
                    task.Status = "Ignored";
                    task.UpdatedAt = DateTime.Now;
                }

                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message = "Task ignored successfully.",
                    taskId = task.Id,
                    ignoredBy = userId,
                    ignoredByName = userName
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    message = "Error while ignoring task.",
                    error = "An internal server error occurred."
                });
            }
        }

        [HttpPost("{taskId}/mention")]
        public async Task<IActionResult> MentionUsers(int taskId, [FromBody] MentionUserRequest request)
        {
            try
            {
                var userIdClaim = User.FindFirst("UserId")?.Value;

                if (!int.TryParse(userIdClaim, out int currentUserId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid or expired token."
                    });
                }

                if (request == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Request is required."
                    });
                }

                var mentionedUserIds = (request.MentionedUserIds ?? new List<int>())
                    .Where(id => id > 0)
                    .Distinct()
                    .ToList();

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(t => t.Id == taskId);

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                if (!task.GroupId.HasValue)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Only group tasks can contain mentions."
                    });
                }

                int groupId = task.GroupId.Value;

                bool currentUserIsMember = await _context.GroupMembers
                    .AnyAsync(m =>
                        m.GroupId == groupId &&
                        m.UserId == currentUserId);

                if (!currentUserIsMember)
                {
                    return Forbid();
                }

                if (mentionedUserIds.Count == 0)
                {
                    var existingMentions = await _context.TaskMentions
                        .Where(x => x.TaskId == taskId)
                        .Include(x => x.MentionedUser)
                        .Include(x => x.MentionedByNavigation)
                        .Select(x => new
                        {
                            id = x.Id,
                            taskId = x.TaskId,
                            mentionedUserId = x.MentionedUserId,
                            mentionedUserName =
                                ((x.MentionedUser.FirstName ?? "") + " " +
                                 (x.MentionedUser.LastName ?? "")).Trim(),
                            mentionedBy = x.MentionedBy,
                            mentionedAt = x.MentionedAt
                        })
                        .OrderByDescending(x => x.mentionedAt)
                        .ToListAsync();

                    return Ok(new
                    {
                        success = true,
                        message = "No members were selected for mention.",
                        data = existingMentions
                    });
                }

                if (mentionedUserIds.Contains(currentUserId))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "You cannot mention yourself."
                    });
                }

                var validGroupMemberIds = await _context.GroupMembers
                    .Where(m =>
                        m.GroupId == groupId &&
                        m.UserId.HasValue &&
                        mentionedUserIds.Contains(m.UserId.Value))
                    .Select(m => m.UserId!.Value)
                    .Distinct()
                    .ToListAsync();

                var invalidUserIds = mentionedUserIds
                    .Except(validGroupMemberIds)
                    .ToList();

                if (invalidUserIds.Count > 0)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "One or more selected users are not members of this group.",
                        invalidUserIds = invalidUserIds
                    });
                }

                var alreadyMentionedUserIds = await _context.TaskMentions
                    .Where(x =>
                        x.TaskId == taskId &&
                        mentionedUserIds.Contains(x.MentionedUserId))
                    .Select(x => x.MentionedUserId)
                    .ToListAsync();

                var newMentionedUserIds = mentionedUserIds
                    .Except(alreadyMentionedUserIds)
                    .ToList();

                var sender = await _context.Users
                    .FirstOrDefaultAsync(u => u.Id == currentUserId);

                string senderName =
                    $"{sender?.FirstName ?? ""} {sender?.LastName ?? ""}".Trim();

                if (string.IsNullOrWhiteSpace(senderName))
                {
                    senderName = "A group member";
                }

                string taskTitle = task.Title ?? "a task";

                var mentionedUsers = await _context.Users
                    .Where(u => newMentionedUserIds.Contains(u.Id))
                    .ToListAsync();

                var newMentions = new List<TaskMention>();
                var newNotifications = new List<Notification>();

                foreach (var mentionedUser in mentionedUsers)
                {
                    var mention = new TaskMention
                    {
                        TaskId = taskId,
                        MentionedUserId = mentionedUser.Id,
                        MentionedBy = currentUserId,
                        MentionedAt = DateTime.Now
                    };

                    newMentions.Add(mention);

                    var notification = new Notification
                    {
                        TaskId = taskId,
                        UserId = mentionedUser.Id,
                        SenderId = currentUserId,
                        Type = "Mention",
                        Message = $"{senderName} mentioned you in task \"{taskTitle}\".",
                        IsRead = false,
                        SentAt = DateTime.Now
                    };

                    newNotifications.Add(notification);
                }

                if (newMentions.Count > 0)
                {
                    _context.TaskMentions.AddRange(newMentions);
                }

                if (newNotifications.Count > 0)
                {
                    _context.Notifications.AddRange(newNotifications);
                }

                await _context.SaveChangesAsync();

                var result = newMentions
                    .Select(mention =>
                    {
                        var user = mentionedUsers
                            .FirstOrDefault(u => u.Id == mention.MentionedUserId);

                        return new
                        {
                            id = mention.Id,
                            taskId = mention.TaskId,
                            mentionedUserId = mention.MentionedUserId,
                            mentionedUserName =
                                $"{user?.FirstName ?? ""} {user?.LastName ?? ""}".Trim(),
                            mentionedBy = mention.MentionedBy,
                            mentionedAt = mention.MentionedAt
                        };
                    })
                    .ToList();

                return Ok(new
                {
                    success = true,
                    message = newMentions.Count == 0
                        ? "All selected members were already mentioned."
                        : $"{newMentions.Count} member(s) mentioned successfully.",
                    data = result,
                    alreadyMentionedUserIds = alreadyMentionedUserIds
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An internal server error occurred."
                });
            }
        }

        [HttpGet("{taskId}/mentions")]
        public async Task<IActionResult> GetTaskMentions(int taskId)
        {
            try
            {
                var userIdClaim = User.FindFirst("UserId")?.Value;

                if (!int.TryParse(userIdClaim, out int currentUserId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid or expired token."
                    });
                }

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(t => t.Id == taskId);

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                if (!task.GroupId.HasValue)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "This is not a group task."
                    });
                }

                int groupId = task.GroupId.Value;

                bool isMember = await _context.GroupMembers
                    .AnyAsync(m =>
                        m.GroupId == groupId &&
                        m.UserId == currentUserId);

                if (!isMember)
                {
                    return Forbid();
                }

                var mentions = await _context.TaskMentions
                    .Where(x => x.TaskId == taskId)
                    .Include(x => x.MentionedUser)
                    .Include(x => x.MentionedByNavigation)
                    .Select(x => new
                    {
                        id = x.Id,

                        taskId = x.TaskId,

                        mentionedUserId = x.MentionedUserId,

                        mentionedUserName =
                            ((x.MentionedUser.FirstName ?? "") + " " +
                             (x.MentionedUser.LastName ?? "")).Trim(),

                        mentionedBy = x.MentionedBy,

                        mentionedByName =
                            ((x.MentionedByNavigation.FirstName ?? "") + " " +
                             (x.MentionedByNavigation.LastName ?? "")).Trim(),

                        mentionedAt = x.MentionedAt
                    })
                    .OrderByDescending(x => x.mentionedAt)
                    .ToListAsync();

                return Ok(new
                {
                    success = true,
                    count = mentions.Count,
                    data = mentions
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An internal server error occurred."
                });
            }
        }

        [HttpGet("group/{groupId}/dashboard")]
        public async Task<IActionResult> GetGroupDashboard(int groupId)
        {
            try
            {
                var userIdClaim = User.FindFirst("UserId")?.Value;

                if (!int.TryParse(userIdClaim, out int currentUserId))
                {
                    return Unauthorized(new
                    {
                        message = "Invalid user authentication."
                    });
                }

                var group = await _context.GroupsUsers
                    .FirstOrDefaultAsync(g => g.Id == groupId);

                if (group == null)
                {
                    return NotFound(new
                    {
                        message = "Group not found."
                    });
                }

                var isMember = await _context.GroupMembers
                    .AnyAsync(gm =>
                        gm.GroupId == groupId &&
                        gm.UserId == currentUserId);

                var isCreator = group.CreatedBy == currentUserId;

                if (!isMember && !isCreator)
                {
                    return Forbid();
                }

                var utcNow = TemporaryMembers.NowUtc();

                var members = await (
                    from gm in _context.GroupMembers
                    join u in _context.Users
                        on gm.UserId equals u.Id into userJoin
                    from u in userJoin.DefaultIfEmpty()
                    where gm.GroupId == groupId &&
                          (!gm.IsTemporary ||
                           (gm.ExpiresAtUtc != null && gm.ExpiresAtUtc > utcNow))
                    select new
                    {
                        id = gm.Id,
                        userId = gm.UserId,
                        name = u != null
                            ? (!string.IsNullOrWhiteSpace(gm.Name)
                                ? gm.Name
                                : (u.FirstName + " " + u.LastName).Trim())
                            : gm.Name,
                        phone = u != null
                            ? u.PhoneNumber
                            : gm.Phone,
                        role = gm.Role,
                        isRegistered = gm.UserId != null,

                        // Temporary membership: the dashboard renders the same
                        // countdown badge as the member screen.
                        isTemporary = gm.IsTemporary,
                        expiresAtUtc = gm.ExpiresAtUtc,
                        hoursRemaining = (!gm.IsTemporary || gm.ExpiresAtUtc == null)
                            ? (int?)null
                            : (int?)EF.Functions.DateDiffHour(utcNow, gm.ExpiresAtUtc.Value)
                    }
                ).ToListAsync();

                var tasks = await (
                    from t in _context.Tasks
                    join creator in _context.Users
                        on t.CreatedBy equals creator.Id into creatorJoin
                    from creator in creatorJoin.DefaultIfEmpty()

                    join assigned in _context.Users
                        on t.AssignedTo equals assigned.Id into assignedJoin
                    from assigned in assignedJoin.DefaultIfEmpty()

                    where t.GroupId == groupId

                    select new
                    {
                        id = t.Id,
                        title = t.Title,
                        description = t.Description,
                        isTimeBased = t.IsTimeBased,

                        dueDate = t.DueDate,
                        dueTime = t.DueTime,

                        groupId = t.GroupId,

                        createdBy = t.CreatedBy,
                        createdByName = creator != null
                            ? (creator.FirstName + " " + creator.LastName).Trim()
                            : "",

                        assignedTo = t.AssignedTo,
                        assignedToName = assigned != null
                            ? (assigned.FirstName + " " + assigned.LastName).Trim()
                            : "",

                        status = t.Status,

                        latitude = t.Latitude,
                        longitude = t.Longitude,

                        geofenceRadiusMeters =
                            t.GeofenceRadiusMeters,

                        geofenceEnabled =
                            t.GeofenceEnabled,

                        isGroupArrival = t.IsGroupArrival,
                        groupArrivalStatus = t.GroupArrivalStatus,
                        destinationName = t.DestinationName,
                        destinationAddress = t.DestinationAddress,
                        requiredCount = _context.TaskRequiredMembers.Count(m => m.TaskId == t.Id),
                        arrivedCount = _context.TaskRequiredMembers.Count(m => m.TaskId == t.Id && m.HasArrived),

                        createdAt = t.CreatedAt,
                        updatedAt = t.UpdatedAt
                    }
                )
                .OrderByDescending(t => t.createdAt)
                .ToListAsync();

                var taskIds = tasks
                    .Select(t => t.id)
                    .ToList();

                var mentions = await (
                    from tm in _context.TaskMentions
                    join u in _context.Users
                        on tm.MentionedUserId equals u.Id
                    where taskIds.Contains(tm.TaskId)
                    select new
                    {
                        taskId = tm.TaskId,
                        mentionedUserId = tm.MentionedUserId,
                        mentionedUserName =
                            (u.FirstName + " " + u.LastName).Trim(),
                        mentionedAt = tm.MentionedAt
                    }
                ).ToListAsync();

                var activityRows = await (
                    from n in _context.Notifications
                    join s in _context.Users
                        on n.SenderId equals s.Id into senderJoin
                    from s in senderJoin.DefaultIfEmpty()
                    where taskIds.Contains(n.TaskId)
                    orderby n.SentAt descending
                    select new
                    {
                        id = n.Id,
                        taskId = n.TaskId,
                        taskTitle = n.Task.Title,
                        type = n.Type,
                        message = n.Message,
                        senderId = n.SenderId,
                        senderName = s != null
                            ? (s.FirstName + " " + s.LastName).Trim()
                            : null,
                        isRead = n.IsRead,
                        sentAt = n.SentAt
                    })
                    .Take(60)
                    .ToListAsync();

                var recentActivity = activityRows
                    .GroupBy(a => new
                    {
                        a.taskId,
                        a.type,
                        a.senderId,
                        a.message
                    })
                    .Select(g => g.First())
                    .OrderByDescending(a => a.sentAt)
                    .Take(15)
                    .ToList();

                var taskResult = tasks.Select(t => new
                {
                    t.id,
                    t.title,
                    t.description,
                    t.isTimeBased,
                    t.dueDate,
                    t.dueTime,
                    t.groupId,
                    t.createdBy,
                    t.createdByName,
                    t.assignedTo,
                    t.assignedToName,
                    t.status,
                    t.latitude,
                    t.longitude,
                    t.geofenceRadiusMeters,
                    t.geofenceEnabled,
                    t.isGroupArrival,
                    t.groupArrivalStatus,
                    t.destinationName,
                    t.destinationAddress,
                    t.requiredCount,
                    t.arrivedCount,
                    t.createdAt,
                    t.updatedAt,

                    mentions = mentions
                        .Where(m => m.taskId == t.id)
                        .Select(m => new
                        {
                            m.mentionedUserId,
                            m.mentionedUserName,
                            m.mentionedAt
                        })
                        .ToList()
                }).ToList();

                var pendingCount = taskResult.Count(t =>
                    !string.Equals(
                        t.status,
                        "Done",
                        StringComparison.OrdinalIgnoreCase));

                var completedCount = taskResult.Count(t =>
                    string.Equals(
                        t.status,
                        "Done",
                        StringComparison.OrdinalIgnoreCase));

                return Ok(new
                {
                    groupId = group.Id,
                    groupName = group.Name,
                    isCreator = isCreator,
                    createdBy = group.CreatedBy,

                    totalMembers = members.Count,

                    members = members,

                    totalTasks = taskResult.Count,

                    pendingTasks = pendingCount,

                    completedTasks = completedCount,

                    tasks = taskResult,

                    recentActivity = recentActivity
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    "GetGroupDashboard Error: " +
                    ex.ToString());

                return StatusCode(500, new
                {
                    message = "Failed to load group dashboard.",
                    error = "An internal server error occurred."
                });
            }
        }

        [HttpPost("group/{id}/leave")]
        public async Task<IActionResult> LeaveGroup(int id)
        {
            try
            {
                var userId = GetCurrentUserId();
                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                var group = await _context.GroupsUsers
                    .AsNoTracking()
                    .FirstOrDefaultAsync(g => g.Id == id);

                if (group == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        code = "GROUP_NOT_FOUND",
                        message = "Group not found."
                    });
                }

                if (group.CreatedBy == userId.Value)
                {
                    return BadRequest(new
                    {
                        success = false,
                        code = "CREATOR_CANNOT_LEAVE",
                        message = "The group creator cannot exit. Delete the group instead."
                    });
                }

                var isMember = await _context.GroupMembers
                    .AnyAsync(m => m.GroupId == id && m.UserId == userId.Value);

                if (!isMember)
                {
                    return NotFound(new
                    {
                        success = false,
                        code = "NOT_A_MEMBER",
                        message = "You are not a member of this group."
                    });
                }

                await using var transaction = await _context.Database.BeginTransactionAsync();

                await _context.Tasks
                    .Where(t => t.GroupId == id &&
                                t.AssignedTo == userId.Value &&
                                t.Status != "Done")
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(t => t.AssignedTo, (int?)null)
                        .SetProperty(t => t.UpdatedAt, DateTime.Now));

                await _context.GroupMembers
                    .Where(m => m.GroupId == id && m.UserId == userId.Value)
                    .ExecuteDeleteAsync();

                await transaction.CommitAsync();

                return Ok(new
                {
                    success = true,
                    message = "You left the group.",
                    groupId = id
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("LeaveGroup Error: " + ex.Message);
                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to leave group."
                });
            }
        }

    }

    public class SnoozeTaskRequest
    {
        public int MinutesToSnooze { get; set; }
    }

    public class MentionUserRequest
    {
        public List<int> MentionedUserIds { get; set; } = new List<int>();
    }
}




































































































//using Microsoft.AspNetCore.Authorization;
//using Microsoft.AspNetCore.Http;
//using Microsoft.AspNetCore.Mvc;
//using Microsoft.EntityFrameworkCore;
//using System.Security.Claims;
//using TODOLISTAPI.Models;

//namespace TODOLISTAPI.Controllers
//{
//    [Route("api/[controller]")]
//    [ApiController]
//    [Authorize]

//    public class TaskController : ControllerBase
//    {
//        private readonly TodoSmartAlertsContext _context;

//        public TaskController(TodoSmartAlertsContext context)
//        {
//            _context = context;
//        }

//        private int? GetCurrentUserId()
//        {
//            var claim =
//                User.FindFirstValue(ClaimTypes.NameIdentifier)
//                ?? User.FindFirstValue("UserId");

//            if (int.TryParse(claim, out int userId))
//            {
//                return userId;
//            }

//            return null;
//        }

//        [HttpPost("{id}/done")]
//        public async Task<IActionResult> MarkDone(int id)
//        {
//            try
//            {
//                var userId = GetCurrentUserId();

//                if (userId == null)
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "User is not authenticated."
//                    });
//                }

//                var task = await _context.Tasks
//                    .FirstOrDefaultAsync(t =>
//                        t.Id == id &&
//                        (
//                            t.AssignedTo == userId.Value ||
//                            (
//                                t.AssignedTo == null &&
//                                t.CreatedBy == userId.Value
//                            )
//                        ));

//                if (task == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Task not found."
//                    });
//                }

//                if (task.Status == "Done")
//                {
//                    return Ok(new
//                    {
//                        success = true,
//                        message = "Task is already marked as done.",
//                        taskId = task.Id,
//                        status = task.Status
//                    });
//                }

//                task.Status = "Done";
//                task.UpdatedAt = DateTime.Now;

//                var doneBy = await _context.Users
//                    .FirstOrDefaultAsync(u => u.Id == userId.Value);

//                var doneByName = doneBy != null
//                    ? ($"{doneBy.FirstName} {doneBy.LastName}").Trim()
//                    : "Someone";

//                var doneReceivers = new List<int>();

//                if (task.GroupId != null)
//                {
//                    doneReceivers = await _context.GroupMembers
//                        .Where(m =>
//                            m.GroupId == task.GroupId.Value &&
//                            m.UserId != null &&
//                            m.UserId != userId.Value)
//                        .Select(m => m.UserId!.Value)
//                        .Distinct()
//                        .ToListAsync();
//                }
//                else
//                {
//                    int? otherParty =
//                        task.CreatedBy != userId.Value
//                            ? task.CreatedBy
//                            : task.AssignedTo;

//                    if (
//                        otherParty != null &&
//                        otherParty != userId.Value)
//                    {
//                        doneReceivers.Add(otherParty.Value);
//                    }
//                }

//                var forwardedDelivery = await _context.ForwardedTasks
//                    .Where(f =>
//                        f.OriginalTaskId == task.Id &&
//                        f.ForwardedTo == userId.Value)
//                    .OrderByDescending(f => f.ForwardedAt)
//                    .FirstOrDefaultAsync();

//                int? originalTaskIdForForwarder = null;

//                if (forwardedDelivery != null)
//                {

//                    originalTaskIdForForwarder = await _context.ForwardedTasks
//                        .Where(f =>
//                            f.ForwardedBy == forwardedDelivery.ForwardedBy &&
//                            f.ForwardedTo == forwardedDelivery.ForwardedTo &&
//                            f.Id < forwardedDelivery.Id &&
//                            f.OriginalTaskId != task.Id)
//                        .OrderByDescending(f => f.Id)
//                        .Select(f => (int?)f.OriginalTaskId)
//                        .FirstOrDefaultAsync();

//                    if (
//                        forwardedDelivery.ForwardedBy != userId.Value &&
//                        !doneReceivers.Contains(forwardedDelivery.ForwardedBy))
//                    {
//                        doneReceivers.Add(forwardedDelivery.ForwardedBy);
//                    }
//                }

//                if (doneReceivers.Count == 0)
//                {
//                    doneReceivers.Add(userId.Value);
//                }

//                foreach (var receiverId in doneReceivers)
//                {

//                    bool receiverIsForwarder =
//                        forwardedDelivery != null &&
//                        receiverId == forwardedDelivery.ForwardedBy &&
//                        receiverId != userId.Value;

//                    _context.Notifications.Add(new Notification
//                    {
//                        TaskId = receiverIsForwarder && originalTaskIdForForwarder.HasValue
//                            ? originalTaskIdForForwarder.Value
//                            : task.Id,
//                        UserId = receiverId,
//                        SenderId = userId.Value,
//                        Type = "TaskDone",
//                        Message = receiverId == userId.Value
//                            ? $"You completed the task \"{task.Title}\"."
//                            : $"{doneByName} completed the task \"{task.Title}\".",
//                        IsRead = false,
//                        SentAt = DateTime.Now
//                    });
//                }

//                await _context.SaveChangesAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Task marked as done successfully.",
//                    taskId = task.Id,
//                    status = task.Status
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpGet("groups")]
//        public async Task<IActionResult> GetGroups()
//        {
//            try
//            {

//                var userId = GetCurrentUserId();
//                if (userId == null)
//                {
//                    return Unauthorized(new { success = false, message = "User is not authenticated." });
//                }

//                var groups = await _context.GroupsUsers
//                    .Where(g => g.CreatedBy == userId.Value ||
//                                g.GroupMembers.Any(m => m.UserId == userId.Value))
//                    .Include(g => g.GroupMembers)
//                    .ThenInclude(m => m.User)
//                    .Select(g => new
//                    {
//                        id = g.Id,
//                        name = g.Name,
//                        createdBy = g.CreatedBy,
//                        createdAt = g.CreatedAt,
//                        memberCount = g.GroupMembers.Count(),
//                        members = g.GroupMembers.Select(m => new
//                        {
//                            id = m.Id,
//                            displayName = m.User != null
//                                ? (!string.IsNullOrWhiteSpace(m.Name)
//                                    ? m.Name
//                                    : ((m.User.FirstName ?? "") + " " + (m.User.LastName ?? "")).Trim())
//                                : m.Name,
//                            name = m.User != null
//                                ? (!string.IsNullOrWhiteSpace(m.Name)
//                                    ? m.Name
//                                    : ((m.User.FirstName ?? "") + " " + (m.User.LastName ?? "")).Trim())
//                                : m.Name,
//                            phone = m.User != null ? m.User.PhoneNumber : m.Phone,
//                            role = m.Role,
//                            userId = m.UserId,
//                            isRegistered = m.UserId != null
//                        }).ToList()
//                    })
//                    .ToListAsync();

//                return Ok(new { success = true, message = "Groups loaded successfully.", data = groups });
//            }
//            catch (Exception)
//            {
//                return StatusCode(500, new { success = false, message = "Failed to load groups." });
//            }
//        }

//        [HttpGet("group")]
//        public async Task<IActionResult> GetGroupTasks([FromQuery] string? tab, [FromQuery] bool isTimeBased, [FromQuery] int groupId)
//        {
//            try
//            {

//                var userId = GetCurrentUserId();
//                if (userId == null)
//                {
//                    return Unauthorized(new { success = false, message = "User is not authenticated." });
//                }

//                bool canSeeGroup = await _context.GroupsUsers.AnyAsync(g =>
//                    g.Id == groupId &&
//                    (g.CreatedBy == userId.Value ||
//                     g.GroupMembers.Any(m => m.UserId == userId.Value)));
//                if (!canSeeGroup)
//                {
//                    return NotFound(new { success = false, message = "Group not found." });
//                }

//                var today = DateOnly.FromDateTime(DateTime.Today);

//                IQueryable<Models.Task> query = _context.Tasks
//                    .AsNoTracking()
//                    .Where(x =>
//                        x.GroupId == groupId &&
//                        x.IsTimeBased == isTimeBased &&
//                        x.Status != "Done" &&
//                        x.Status != "Cancelled");

//                switch ((tab ?? "").ToLower())
//                {
//                    case "today":

//                        query = query.Where(x =>
//                            x.DueDate == today);

//                        break;

//                    case "pending":

//                        query = query.Where(x =>
//                            x.Status == "Pending" ||
//                            x.Status == "Snoozed");

//                        break;

//                    case "upcoming":

//                        query = query.Where(x =>
//                            x.DueDate > today);

//                        break;
//                }

//                var tasks = await query
//                    .OrderBy(x => x.DueDate)
//                    .ThenBy(x => x.DueTime)
//                    .Select(x => new
//                    {
//                        id = x.Id,
//                        title = x.Title,
//                        description = x.Description,
//                        dueDate = x.DueDate,
//                        dueTime = x.DueTime,
//                        isTimeBased = x.IsTimeBased,
//                        isCompleted = x.Status == "Done",
//                        status = x.Status,
//                        groupId = x.GroupId,
//                        createdBy = x.CreatedBy,
//                        assignedTo = x.AssignedTo,
//                        createdAt = x.CreatedAt,
//                        updatedAt = x.UpdatedAt
//                    })
//                    .ToListAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Group tasks fetched successfully.",
//                    data = tasks
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpGet("personal")]
//        public async Task<IActionResult> GetPersonalTasks(
//            [FromQuery] string? tab,
//            [FromQuery] bool isTimeBased)
//        {
//            try
//            {
//                var userId = GetCurrentUserId();

//                if (userId == null)
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "User is not authenticated."
//                    });
//                }

//                var today = DateOnly.FromDateTime(DateTime.Today);

//                IQueryable<Models.Task> query = _context.Tasks
//                    .AsNoTracking()
//                    .Where(t =>
//                        t.GroupId == null &&
//                        t.IsTimeBased == isTimeBased &&
//                        (
//                            t.AssignedTo == userId.Value ||
//                            (
//                                t.AssignedTo == null &&
//                                t.CreatedBy == userId.Value
//                            )
//                        ) &&
//                        t.Status != "Done" &&
//                        t.Status != "Cancelled" &&
//                        t.Status != "Ignored");

//                switch ((tab ?? "").ToLower())
//                {
//                    case "today":

//                        query = query.Where(t =>
//                            t.DueDate == today);

//                        break;

//                    case "pending":

//                        query = query.Where(t =>
//                            t.Status == "Pending" ||
//                            t.Status == "Snoozed");

//                        break;

//                    case "upcoming":

//                        query = query.Where(t =>
//                            t.DueDate > today);

//                        break;

//                    case "":

//                        break;
//                }

//                var tasks = await query
//                    .OrderBy(t => t.DueDate)
//                    .ThenBy(t => t.DueTime)
//                    .Select(t => new
//                    {
//                        id = t.Id,

//                        title = t.Title,

//                        description = t.Description,

//                        dueDate = t.DueDate,

//                        dueTime = t.DueTime,

//                        isTimeBased = t.IsTimeBased,

//                        status = t.Status,

//                        isCompleted = false,

//                        groupId = t.GroupId,

//                        latitude = t.Latitude,

//                        longitude = t.Longitude,

//                        geofenceRadiusMeters = t.GeofenceRadiusMeters,

//                        geofenceEnabled = t.GeofenceEnabled,

//                        isForwarded = _context.ForwardedTasks.Any(f =>
//                            f.OriginalTaskId == t.Id &&
//                            f.ForwardedTo == userId.Value),

//                        forwardedByUserId = _context.ForwardedTasks
//                            .Where(f =>
//                                f.OriginalTaskId == t.Id &&
//                                f.ForwardedTo == userId.Value)
//                            .OrderByDescending(f => f.ForwardedAt)
//                            .Select(f => (int?)f.ForwardedBy)
//                            .FirstOrDefault(),

//                        forwardedByName = _context.ForwardedTasks
//                            .Where(f =>
//                                f.OriginalTaskId == t.Id &&
//                                f.ForwardedTo == userId.Value)
//                            .OrderByDescending(f => f.ForwardedAt)
//                            .Select(f => ((f.ForwardedByNavigation.FirstName ?? "") + " " +
//                                           (f.ForwardedByNavigation.LastName ?? "")).Trim())
//                            .FirstOrDefault(),

//                        forwardedAt = _context.ForwardedTasks
//                            .Where(f =>
//                                f.OriginalTaskId == t.Id &&
//                                f.ForwardedTo == userId.Value)
//                            .OrderByDescending(f => f.ForwardedAt)
//                            .Select(f => (DateTime?)f.ForwardedAt)
//                            .FirstOrDefault(),

//                        hasForwards = _context.ForwardedTasks.Any(f =>
//                            f.OriginalTaskId == t.Id &&
//                            f.ForwardedBy == userId.Value),

//                        forwardedToCount = _context.ForwardedTasks
//                            .Count(f =>
//                                f.OriginalTaskId == t.Id &&
//                                f.ForwardedBy == userId.Value),

//                        forwardedDoneCount = _context.ForwardedTasks
//                            .Count(f =>
//                                f.OriginalTaskId == t.Id &&
//                                f.ForwardedBy == userId.Value &&
//                                _context.ForwardedTasks.Any(d =>
//                                    d.ForwardedBy == userId.Value &&
//                                    d.ForwardedTo == f.ForwardedTo &&
//                                    d.Id > f.Id &&
//                                    _context.Tasks.Any(ct =>
//                                        ct.Id == d.OriginalTaskId &&
//                                        ct.CreatedBy == f.ForwardedTo &&
//                                        ct.AssignedTo == f.ForwardedTo &&
//                                        ct.Status == "Done"))),

//                        forwardedIgnoredCount = _context.ForwardedTasks
//                            .Count(f =>
//                                f.OriginalTaskId == t.Id &&
//                                f.ForwardedBy == userId.Value &&
//                                _context.ForwardedTasks.Any(d =>
//                                    d.ForwardedBy == userId.Value &&
//                                    d.ForwardedTo == f.ForwardedTo &&
//                                    d.Id > f.Id &&
//                                    _context.Tasks.Any(ct =>
//                                        ct.Id == d.OriginalTaskId &&
//                                        ct.CreatedBy == f.ForwardedTo &&
//                                        ct.AssignedTo == f.ForwardedTo &&
//                                        ct.Status == "Ignored")))
//                    })
//                    .ToListAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Personal dashboard tasks fetched successfully.",
//                    count = tasks.Count,
//                    data = tasks
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "Failed to fetch personal dashboard tasks.",
//                    error = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpGet("task/{id}")]
//        public async Task<IActionResult> GetTaskById(int id)
//        {
//            try
//            {
//                var userId = GetCurrentUserId();

//                if (userId == null)
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "User is not authenticated."
//                    });
//                }

//                var task = await _context.Tasks
//                    .AsNoTracking()
//                    .Where(t => t.Id == id)
//                    .Select(t => new
//                    {
//                        t.Id,
//                        t.Title,
//                        t.Description,
//                        t.IsTimeBased,
//                        t.DueDate,
//                        t.DueTime,
//                        t.GroupId,

//                        GroupName =
//                            t.Group != null
//                                ? t.Group.Name
//                                : null,

//                        t.CreatedBy,

//                        CreatedByName =
//                            ((t.CreatedByNavigation.FirstName ?? "") + " " +
//                             (t.CreatedByNavigation.LastName ?? "")).Trim(),

//                        t.AssignedTo,

//                        AssignedToName =
//                            t.AssignedToNavigation != null
//                                ? ((t.AssignedToNavigation.FirstName ?? "") + " " +
//                                   (t.AssignedToNavigation.LastName ?? "")).Trim()
//                                : null,

//                        t.Status,
//                        t.Latitude,
//                        t.Longitude,
//                        t.GeofenceRadiusMeters,
//                        t.GeofenceEnabled,
//                        t.CreatedAt,
//                        t.UpdatedAt
//                    })
//                    .FirstOrDefaultAsync();

//                if (task == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Task not found."
//                    });
//                }

//                bool allowed =
//                    task.CreatedBy == userId.Value ||
//                    task.AssignedTo == userId.Value ||
//                    (
//                        task.GroupId != null &&
//                        await _context.GroupMembers.AnyAsync(m =>
//                            m.GroupId == task.GroupId &&
//                            m.UserId == userId.Value)
//                    );

//                if (!allowed)
//                {
//                    return Forbid();
//                }

//                bool isTimeBased =
//                    task.IsTimeBased &&
//                    task.DueTime.HasValue;

//                bool hasPlace =
//                    task.Latitude != null &&
//                    task.Longitude != null;

//                return Ok(new
//                {
//                    success = true,
//                    message = "Task fetched successfully.",
//                    data = new
//                    {
//                        id = task.Id,
//                        title = task.Title,
//                        description = task.Description,

//                        isTimeBased = isTimeBased,
//                        isLocationBased = hasPlace,

//                        isCompleted =
//                            string.Equals(
//                                task.Status,
//                                "Done",
//                                StringComparison.OrdinalIgnoreCase),

//                        status = task.Status,

//                        dueDate = task.DueDate,
//                        dueTime = task.DueTime,

//                        groupId = task.GroupId,
//                        groupName = task.GroupName,

//                        createdBy = task.CreatedBy,
//                        createdByName = task.CreatedByName,

//                        assignedTo = task.AssignedTo,
//                        assignedToName = task.AssignedToName,

//                        latitude = task.Latitude,
//                        longitude = task.Longitude,
//                        geofenceRadiusMeters = task.GeofenceRadiusMeters,
//                        geofenceEnabled = task.GeofenceEnabled,

//                        isForwarded = _context.ForwardedTasks.Any(f =>
//                            f.OriginalTaskId == task.Id &&
//                            f.ForwardedTo == userId.Value),

//                        forwardedByUserId = _context.ForwardedTasks
//                            .Where(f =>
//                                f.OriginalTaskId == task.Id &&
//                                f.ForwardedTo == userId.Value)
//                            .OrderByDescending(f => f.ForwardedAt)
//                            .Select(f => (int?)f.ForwardedBy)
//                            .FirstOrDefault(),

//                        forwardedByName = _context.ForwardedTasks
//                            .Where(f =>
//                                f.OriginalTaskId == task.Id &&
//                                f.ForwardedTo == userId.Value)
//                            .OrderByDescending(f => f.ForwardedAt)
//                            .Select(f => ((f.ForwardedByNavigation.FirstName ?? "") + " " +
//                                           (f.ForwardedByNavigation.LastName ?? "")).Trim())
//                            .FirstOrDefault(),

//                        forwardedAt = _context.ForwardedTasks
//                            .Where(f =>
//                                f.OriginalTaskId == task.Id &&
//                                f.ForwardedTo == userId.Value)
//                            .OrderByDescending(f => f.ForwardedAt)
//                            .Select(f => (DateTime?)f.ForwardedAt)
//                            .FirstOrDefault(),

//                        createdAt = task.CreatedAt,
//                        updatedAt = task.UpdatedAt
//                    }
//                });
//            }
//            catch (Exception ex)
//            {
//                Console.WriteLine("GetTaskById Error: " + ex.Message);

//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "Failed to fetch task."
//                });
//            }
//        }

//        [HttpDelete("task/{id}")]
//        public async Task<IActionResult> DeleteTask(int id)
//        {
//            try
//            {
//                var userId = GetCurrentUserId();

//                if (userId == null)
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "User is not authenticated."
//                    });
//                }

//                var task = await _context.Tasks
//                    .FirstOrDefaultAsync(t =>
//                        t.Id == id &&
//                        (t.AssignedTo == userId.Value || t.CreatedBy == userId.Value));

//                if (task == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Task not found."
//                    });
//                }

//                _context.Tasks.Remove(task);

//                await _context.SaveChangesAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Task deleted successfully.",
//                    taskId = id
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpDelete("group/{id}")]
//        public async Task<IActionResult> DeleteGroup(int id)
//        {
//            try
//            {

//                var userId = GetCurrentUserId();
//                if (userId == null)
//                {
//                    return Unauthorized(new { success = false, message = "User is not authenticated." });
//                }

//                var group = await _context.GroupsUsers
//                    .Include(g => g.Tasks)
//                    .Include(g => g.GroupMembers)
//                    .FirstOrDefaultAsync(g => g.Id == id);

//                if (group == null)
//                {
//                    return NotFound(new { success = false, message = "Group not found." });
//                }

//                if (group.CreatedBy != userId.Value)
//                {
//                    return Forbid();
//                }

//                if (group.Tasks != null && group.Tasks.Any())
//                {
//                    _context.Tasks.RemoveRange(group.Tasks);
//                }

//                if (group.GroupMembers != null && group.GroupMembers.Any())
//                {
//                    _context.GroupMembers.RemoveRange(group.GroupMembers);
//                }

//                _context.GroupsUsers.Remove(group);
//                await _context.SaveChangesAsync();

//                return Ok(new { success = true, message = "Group deleted successfully.", groupId = id });
//            }
//            catch (Exception)
//            {
//                return StatusCode(500, new { success = false, message = "Failed to delete group." });
//            }
//        }

//        [HttpPost("{id}/snooze")]
//        public async Task<IActionResult> SnoozeTask(
//            int id,
//            [FromBody] SnoozeTaskRequest request)
//        {
//            try
//            {
//                var userId = GetCurrentUserId();

//                if (userId == null)
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "User is not authenticated."
//                    });
//                }

//                if (request == null)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Request body is required."
//                    });
//                }

//                if (request.MinutesToSnooze < 1 ||
//                    request.MinutesToSnooze > 1440)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "MinutesToSnooze must be between 1 and 1440."
//                    });
//                }

//                var task = await _context.Tasks
//                    .FirstOrDefaultAsync(x =>
//                        x.Id == id &&
//                        (
//                            x.AssignedTo == userId.Value ||
//                            (
//                                x.AssignedTo == null &&
//                                x.CreatedBy == userId.Value
//                            )
//                        ));

//                if (task == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Task not found."
//                    });
//                }

//                if (task.Status == "Done")
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Completed task cannot be snoozed."
//                    });
//                }

//                if (task.DueDate == null)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Task has no due date."
//                    });
//                }

//                DateTime wakeTime =
//                    DateTime.Now.AddMinutes(request.MinutesToSnooze);

//                var snoozeLog = new SnoozeLog
//                {
//                    TaskId = task.Id,
//                    UserId = userId.Value,
//                    SnoozedAt = DateTime.Now,
//                    WakeAt = wakeTime
//                };

//                _context.SnoozeLogs.Add(snoozeLog);

//                task.UpdatedAt = DateTime.Now;

//                await _context.SaveChangesAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message =
//                        $"Task snoozed for {request.MinutesToSnooze} minutes.",
//                    taskId = task.Id,
//                    wakeAt = wakeTime,
//                    dueDate = task.DueDate,
//                    dueTime = task.DueTime,
//                    status = task.Status
//                });
//            }
//            catch (Exception)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpGet("clashes")]
//        public async Task<IActionResult> GetClashes()
//        {
//            try
//            {
//                var userId = GetCurrentUserId();

//                if (userId == null)
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "User is not authenticated."
//                    });
//                }

//                var tasks = await _context.Tasks
//                    .AsNoTracking()
//                    .Include(t => t.Group)
//                    .Where(t =>
//                        (
//                            t.AssignedTo == userId.Value ||
//                            (
//                                t.AssignedTo == null &&
//                                t.CreatedBy == userId.Value
//                            )
//                        ) &&
//                        t.Status != "Done" &&
//                        t.Status != "Cancelled" &&
//                        t.DueDate != null &&
//                        t.DueTime != null &&
//                        t.IsTimeBased)
//                    .OrderBy(t => t.DueDate)
//                    .ThenBy(t => t.DueTime)
//                    .ToListAsync();

//                var clashGroups = tasks
//                    .GroupBy(t => new
//                    {
//                        t.DueDate,
//                        t.DueTime
//                    })
//                    .Where(g => g.Count() > 1)
//                    .ToList();

//                var result = clashGroups.Select(g => new
//                {
//                    dueDate = g.Key.DueDate,
//                    dueTime = g.Key.DueTime,

//                    tasks = g.Select(t => new
//                    {
//                        id = t.Id,
//                        title = t.Title,
//                        dueDate = t.DueDate,
//                        dueTime = t.DueTime,
//                        groupName =
//                            t.Group != null
//                                ? t.Group.Name
//                                : null
//                    })
//                });

//                return Ok(new
//                {
//                    success = true,
//                    data = result
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpGet("geofences")]
//        public async Task<IActionResult> GetGeofences()
//        {
//            try
//            {
//                var userId = GetCurrentUserId();

//                if (userId == null)
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "User is not authenticated."
//                    });
//                }

//                var geofences = await _context.Tasks
//                    .AsNoTracking()
//                    .Include(t => t.Group)
//                    .Where(t =>
//                        (
//                            t.AssignedTo == userId.Value ||
//                            (
//                                t.AssignedTo == null &&
//                                t.CreatedBy == userId.Value
//                            )
//                        ) &&
//                        t.Status != "Done" &&
//                        t.Status != "Cancelled" &&
//                        t.GeofenceEnabled &&
//                        t.Latitude != null &&
//                        t.Longitude != null)
//                    .OrderBy(t => t.DueDate)
//                    .ThenBy(t => t.DueTime)
//                    .Select(t => new
//                    {
//                        id = t.Id,

//                        title = t.Title,

//                        description = t.Description,

//                        latitude = t.Latitude,

//                        longitude = t.Longitude,

//                        geofenceRadiusMeters = t.GeofenceRadiusMeters,

//                        status = t.Status,

//                        dueDate = t.DueDate,

//                        dueTime = t.DueTime,

//                        isTimeBased = t.IsTimeBased,

//                        groupName =
//                            t.Group != null
//                                ? t.Group.Name
//                                : null
//                    })
//                    .ToListAsync();

//                return Ok(new
//                {
//                    success = true,

//                    message = "Geofence targets loaded successfully.",

//                    count = geofences.Count,

//                    data = geofences
//                });
//            }
//            catch (Exception ex)
//            {
//                Console.WriteLine("GetGeofences Error: " + ex.Message);

//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "Failed to load geofence targets."
//                });
//            }
//        }

//        [HttpGet("history")]
//        public async Task<IActionResult> GetTaskHistory(
//         [FromQuery] bool isTimeBased,
//         [FromQuery] bool? locationBased)
//        {
//            try
//            {
//                var userId = GetCurrentUserId();

//                if (userId == null)
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "User is not authenticated."
//                    });
//                }

//                var memberGroupIds = _context.GroupMembers
//                    .Where(gm => gm.UserId == userId.Value)
//                    .Select(gm => (int?)gm.GroupId);

//                var createdGroupIds = _context.GroupsUsers
//                    .Where(g => g.CreatedBy == userId.Value)
//                    .Select(g => (int?)g.Id);

//                var baseQuery = _context.Tasks
//                    .AsNoTracking()
//                    .Where(t =>
//                        t.AssignedTo == userId.Value ||
//                        (
//                            t.AssignedTo == null &&
//                            t.CreatedBy == userId.Value
//                        ) ||
//                        (
//                            t.GroupId != null &&
//                            (memberGroupIds.Contains(t.GroupId) ||
//                             createdGroupIds.Contains(t.GroupId))
//                        ));

//                if (isTimeBased)
//                {

//                    baseQuery = baseQuery.Where(t =>
//                        t.IsTimeBased == true);
//                }
//                else if (locationBased == true)
//                {

//                    baseQuery = baseQuery.Where(t =>
//                        t.IsTimeBased == false &&
//                        t.Latitude != null &&
//                        t.Longitude != null);
//                }
//                else if (locationBased == false)
//                {

//                    baseQuery = baseQuery.Where(t =>
//                        t.IsTimeBased == false &&
//                        t.Latitude == null &&
//                        t.Longitude == null);
//                }
//                else
//                {

//                    baseQuery = baseQuery.Where(t =>
//                        t.IsTimeBased == false);
//                }

//                var doneTasks = await baseQuery
//                    .Where(t =>
//                        t.Status == "Done")
//                    .OrderByDescending(t => t.DueDate)
//                    .ThenByDescending(t => t.DueTime)
//                    .Select(t => new
//                    {
//                        id = t.Id,
//                        title = t.Title,
//                        description = t.Description,
//                        dueDate = t.DueDate,
//                        dueTime = t.DueTime,
//                        isTimeBased = t.IsTimeBased,
//                        status = t.Status,
//                        isCompleted = true,
//                        groupId = t.GroupId,

//                        isLocationBased =
//                            t.Latitude != null &&
//                            t.Longitude != null,

//                        latitude = t.Latitude,
//                        longitude = t.Longitude,
//                        geofenceRadiusMeters = t.GeofenceRadiusMeters,
//                        geofenceEnabled = t.GeofenceEnabled,

//                        isForwarded = _context.ForwardedTasks.Any(f =>
//                            f.OriginalTaskId == t.Id &&
//                            f.ForwardedTo == userId.Value),

//                        forwardedByName = _context.ForwardedTasks
//                            .Where(f =>
//                                f.OriginalTaskId == t.Id &&
//                                f.ForwardedTo == userId.Value)
//                            .OrderByDescending(f => f.ForwardedAt)
//                            .Select(f => ((f.ForwardedByNavigation.FirstName ?? "") + " " +
//                                           (f.ForwardedByNavigation.LastName ?? "")).Trim())
//                            .FirstOrDefault(),

//                        forwardedAt = _context.ForwardedTasks
//                            .Where(f =>
//                                f.OriginalTaskId == t.Id &&
//                                f.ForwardedTo == userId.Value)
//                            .OrderByDescending(f => f.ForwardedAt)
//                            .Select(f => (DateTime?)f.ForwardedAt)
//                            .FirstOrDefault()
//                    })
//                    .ToListAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Completed task history fetched successfully.",

//                    data = new
//                    {
//                        pending = Array.Empty<object>(),
//                        done = doneTasks,
//                        upcoming = Array.Empty<object>()
//                    },

//                    counts = new
//                    {
//                        pending = 0,
//                        done = doneTasks.Count,
//                        upcoming = 0
//                    }
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "Failed to fetch task history.",
//                    error = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpPost("{id}/pick")]
//        public async Task<IActionResult> PickTask(int id)
//        {
//            try
//            {
//                var userIdClaim = User.FindFirst("UserId")?.Value;

//                if (string.IsNullOrEmpty(userIdClaim))
//                    return Unauthorized(new { message = "User not authenticated." });

//                if (!int.TryParse(userIdClaim, out int userId))
//                    return Unauthorized(new { message = "Invalid user ID." });

//                var task = await _context.Tasks
//                    .FirstOrDefaultAsync(t => t.Id == id);

//                if (task == null)
//                    return NotFound(new { message = "Task not found." });

//                if (!task.GroupId.HasValue)
//                    return BadRequest(new { message = "This is not a group task." });

//                if (task.Status != "Pending")
//                    return BadRequest(new
//                    {
//                        message = "This task is no longer available."
//                    });

//                var member = await _context.GroupMembers
//                    .FirstOrDefaultAsync(m =>
//                        m.GroupId == task.GroupId.Value &&
//                        m.UserId == userId);

//                if (member == null)
//                    return Forbid();

//                var user = await _context.Users
//                    .FirstOrDefaultAsync(u => u.Id == userId);

//                if (user == null)
//                    return Unauthorized();

//                task.AssignedTo = userId;

//                var userName = $"{user.FirstName} {user.LastName}".Trim();

//                var groupMemberUserIds = await _context.GroupMembers
//                    .Where(m =>
//                        m.GroupId == task.GroupId.Value &&
//                        m.UserId != null &&
//                        m.UserId != userId)
//                    .Select(m => m.UserId!.Value)
//                    .Distinct()
//                    .ToListAsync();

//                foreach (var receiverId in groupMemberUserIds)
//                {
//                    _context.Notifications.Add(new Notification
//                    {
//                        TaskId = task.Id,
//                        UserId = receiverId,
//                        SenderId = userId,
//                        Type = "TaskPicked",
//                        Message = $"{userName} picked the task \"{task.Title}\".",
//                        IsRead = false,
//                        SentAt = DateTime.Now
//                    });
//                }

//                await _context.SaveChangesAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Task picked successfully.",
//                    taskId = task.Id,
//                    assignedTo = userId,
//                    assignedToName = userName
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    message = "Error while picking task.",
//                    error = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpPost("{id}/ignore")]
//        public async Task<IActionResult> IgnoreTask(int id)
//        {
//            try
//            {
//                var userIdClaim = User.FindFirst("UserId")?.Value;

//                if (string.IsNullOrEmpty(userIdClaim))
//                    return Unauthorized(new { message = "User not authenticated." });

//                if (!int.TryParse(userIdClaim, out int userId))
//                    return Unauthorized(new { message = "Invalid user ID." });

//                var task = await _context.Tasks
//                    .FirstOrDefaultAsync(t => t.Id == id);

//                if (task == null)
//                    return NotFound(new { message = "Task not found." });

//                if (!task.GroupId.HasValue)
//                {
//                    if (task.AssignedTo != userId &&
//                        task.CreatedBy != userId)
//                    {
//                        return Forbid();
//                    }
//                }
//                else
//                {
//                    var member = await _context.GroupMembers
//                        .FirstOrDefaultAsync(m =>
//                            m.GroupId == task.GroupId.Value &&
//                            m.UserId == userId);

//                    if (member == null)
//                        return Forbid();
//                }

//                var user = await _context.Users
//                    .FirstOrDefaultAsync(u => u.Id == userId);

//                if (user == null)
//                    return Unauthorized();

//                var userName = $"{user.FirstName} {user.LastName}".Trim();

//                var receiverIds = new List<int>();
//                int? originalTaskIdForForwarder = null;
//                int? forwarderId = null;

//                if (task.GroupId.HasValue)
//                {

//                    receiverIds = await _context.GroupMembers
//                        .Where(m =>
//                            m.GroupId == task.GroupId.Value &&
//                            m.UserId != null &&
//                            m.UserId != userId)
//                        .Select(m => m.UserId!.Value)
//                        .Distinct()
//                        .ToListAsync();
//                }
//                else
//                {

//                    var forwardedDelivery = await _context.ForwardedTasks
//                        .Where(f =>
//                            f.OriginalTaskId == task.Id &&
//                            f.ForwardedTo == userId)
//                        .OrderByDescending(f => f.ForwardedAt)
//                        .FirstOrDefaultAsync();

//                    if (forwardedDelivery != null)
//                    {
//                        forwarderId = forwardedDelivery.ForwardedBy;

//                        originalTaskIdForForwarder = await _context.ForwardedTasks
//                            .Where(f =>
//                                f.ForwardedBy == forwardedDelivery.ForwardedBy &&
//                                f.ForwardedTo == forwardedDelivery.ForwardedTo &&
//                                f.Id < forwardedDelivery.Id &&
//                                f.OriginalTaskId != task.Id)
//                            .OrderByDescending(f => f.Id)
//                            .Select(f => (int?)f.OriginalTaskId)
//                            .FirstOrDefaultAsync();

//                        if (forwardedDelivery.ForwardedBy != userId)
//                        {
//                            receiverIds.Add(forwardedDelivery.ForwardedBy);
//                        }
//                    }
//                }

//                foreach (var receiverId in receiverIds)
//                {
//                    bool receiverIsForwarder =
//                        forwarderId.HasValue &&
//                        receiverId == forwarderId.Value &&
//                        receiverId != userId;

//                    _context.Notifications.Add(new Notification
//                    {
//                        TaskId = receiverIsForwarder && originalTaskIdForForwarder.HasValue
//                            ? originalTaskIdForForwarder.Value
//                            : task.Id,
//                        UserId = receiverId,
//                        SenderId = userId,
//                        Type = "TaskIgnored",
//                        Message = $"{userName} ignored the task \"{task.Title}\".",
//                        IsRead = false,
//                        SentAt = DateTime.Now
//                    });
//                }

//                if (!task.GroupId.HasValue)
//                {
//                    task.Status = "Ignored";
//                    task.UpdatedAt = DateTime.Now;
//                }

//                await _context.SaveChangesAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Task ignored successfully.",
//                    taskId = task.Id,
//                    ignoredBy = userId,
//                    ignoredByName = userName
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    message = "Error while ignoring task.",
//                    error = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpPost("{taskId}/mention")]
//        public async Task<IActionResult> MentionUsers(int taskId, [FromBody] MentionUserRequest request)
//        {
//            try
//            {
//                var userIdClaim = User.FindFirst("UserId")?.Value;

//                if (!int.TryParse(userIdClaim, out int currentUserId))
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "Invalid or expired token."
//                    });
//                }

//                if (request == null)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Request is required."
//                    });
//                }

//                var mentionedUserIds = (request.MentionedUserIds ?? new List<int>())
//                    .Where(id => id > 0)
//                    .Distinct()
//                    .ToList();

//                var task = await _context.Tasks
//                    .FirstOrDefaultAsync(t => t.Id == taskId);

//                if (task == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Task not found."
//                    });
//                }

//                if (!task.GroupId.HasValue)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Only group tasks can contain mentions."
//                    });
//                }

//                int groupId = task.GroupId.Value;

//                bool currentUserIsMember = await _context.GroupMembers
//                    .AnyAsync(m =>
//                        m.GroupId == groupId &&
//                        m.UserId == currentUserId);

//                if (!currentUserIsMember)
//                {
//                    return Forbid();
//                }

//                if (mentionedUserIds.Count == 0)
//                {
//                    var existingMentions = await _context.TaskMentions
//                        .Where(x => x.TaskId == taskId)
//                        .Include(x => x.MentionedUser)
//                        .Include(x => x.MentionedByNavigation)
//                        .Select(x => new
//                        {
//                            id = x.Id,
//                            taskId = x.TaskId,
//                            mentionedUserId = x.MentionedUserId,
//                            mentionedUserName =
//                                ((x.MentionedUser.FirstName ?? "") + " " +
//                                 (x.MentionedUser.LastName ?? "")).Trim(),
//                            mentionedBy = x.MentionedBy,
//                            mentionedAt = x.MentionedAt
//                        })
//                        .OrderByDescending(x => x.mentionedAt)
//                        .ToListAsync();

//                    return Ok(new
//                    {
//                        success = true,
//                        message = "No members were selected for mention.",
//                        data = existingMentions
//                    });
//                }

//                if (mentionedUserIds.Contains(currentUserId))
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "You cannot mention yourself."
//                    });
//                }

//                var validGroupMemberIds = await _context.GroupMembers
//                    .Where(m =>
//                        m.GroupId == groupId &&
//                        m.UserId.HasValue &&
//                        mentionedUserIds.Contains(m.UserId.Value))
//                    .Select(m => m.UserId!.Value)
//                    .Distinct()
//                    .ToListAsync();

//                var invalidUserIds = mentionedUserIds
//                    .Except(validGroupMemberIds)
//                    .ToList();

//                if (invalidUserIds.Count > 0)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "One or more selected users are not members of this group.",
//                        invalidUserIds = invalidUserIds
//                    });
//                }

//                var alreadyMentionedUserIds = await _context.TaskMentions
//                    .Where(x =>
//                        x.TaskId == taskId &&
//                        mentionedUserIds.Contains(x.MentionedUserId))
//                    .Select(x => x.MentionedUserId)
//                    .ToListAsync();

//                var newMentionedUserIds = mentionedUserIds
//                    .Except(alreadyMentionedUserIds)
//                    .ToList();

//                var sender = await _context.Users
//                    .FirstOrDefaultAsync(u => u.Id == currentUserId);

//                string senderName =
//                    $"{sender?.FirstName ?? ""} {sender?.LastName ?? ""}".Trim();

//                if (string.IsNullOrWhiteSpace(senderName))
//                {
//                    senderName = "A group member";
//                }

//                string taskTitle = task.Title ?? "a task";

//                var mentionedUsers = await _context.Users
//                    .Where(u => newMentionedUserIds.Contains(u.Id))
//                    .ToListAsync();

//                var newMentions = new List<TaskMention>();
//                var newNotifications = new List<Notification>();

//                foreach (var mentionedUser in mentionedUsers)
//                {
//                    var mention = new TaskMention
//                    {
//                        TaskId = taskId,
//                        MentionedUserId = mentionedUser.Id,
//                        MentionedBy = currentUserId,
//                        MentionedAt = DateTime.Now
//                    };

//                    newMentions.Add(mention);

//                    var notification = new Notification
//                    {
//                        TaskId = taskId,
//                        UserId = mentionedUser.Id,
//                        SenderId = currentUserId,
//                        Type = "Mention",
//                        Message = $"{senderName} mentioned you in task \"{taskTitle}\".",
//                        IsRead = false,
//                        SentAt = DateTime.Now
//                    };

//                    newNotifications.Add(notification);
//                }

//                if (newMentions.Count > 0)
//                {
//                    _context.TaskMentions.AddRange(newMentions);
//                }

//                if (newNotifications.Count > 0)
//                {
//                    _context.Notifications.AddRange(newNotifications);
//                }

//                await _context.SaveChangesAsync();

//                var result = newMentions
//                    .Select(mention =>
//                    {
//                        var user = mentionedUsers
//                            .FirstOrDefault(u => u.Id == mention.MentionedUserId);

//                        return new
//                        {
//                            id = mention.Id,
//                            taskId = mention.TaskId,
//                            mentionedUserId = mention.MentionedUserId,
//                            mentionedUserName =
//                                $"{user?.FirstName ?? ""} {user?.LastName ?? ""}".Trim(),
//                            mentionedBy = mention.MentionedBy,
//                            mentionedAt = mention.MentionedAt
//                        };
//                    })
//                    .ToList();

//                return Ok(new
//                {
//                    success = true,
//                    message = newMentions.Count == 0
//                        ? "All selected members were already mentioned."
//                        : $"{newMentions.Count} member(s) mentioned successfully.",
//                    data = result,
//                    alreadyMentionedUserIds = alreadyMentionedUserIds
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpGet("{taskId}/mentions")]
//        public async Task<IActionResult> GetTaskMentions(int taskId)
//        {
//            try
//            {
//                var userIdClaim = User.FindFirst("UserId")?.Value;

//                if (!int.TryParse(userIdClaim, out int currentUserId))
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "Invalid or expired token."
//                    });
//                }

//                var task = await _context.Tasks
//                    .FirstOrDefaultAsync(t => t.Id == taskId);

//                if (task == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Task not found."
//                    });
//                }

//                if (!task.GroupId.HasValue)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "This is not a group task."
//                    });
//                }

//                int groupId = task.GroupId.Value;

//                bool isMember = await _context.GroupMembers
//                    .AnyAsync(m =>
//                        m.GroupId == groupId &&
//                        m.UserId == currentUserId);

//                if (!isMember)
//                {
//                    return Forbid();
//                }

//                var mentions = await _context.TaskMentions
//                    .Where(x => x.TaskId == taskId)
//                    .Include(x => x.MentionedUser)
//                    .Include(x => x.MentionedByNavigation)
//                    .Select(x => new
//                    {
//                        id = x.Id,

//                        taskId = x.TaskId,

//                        mentionedUserId = x.MentionedUserId,

//                        mentionedUserName =
//                            ((x.MentionedUser.FirstName ?? "") + " " +
//                             (x.MentionedUser.LastName ?? "")).Trim(),

//                        mentionedBy = x.MentionedBy,

//                        mentionedByName =
//                            ((x.MentionedByNavigation.FirstName ?? "") + " " +
//                             (x.MentionedByNavigation.LastName ?? "")).Trim(),

//                        mentionedAt = x.MentionedAt
//                    })
//                    .OrderByDescending(x => x.mentionedAt)
//                    .ToListAsync();

//                return Ok(new
//                {
//                    success = true,
//                    count = mentions.Count,
//                    data = mentions
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpGet("group/{groupId}/dashboard")]
//        public async Task<IActionResult> GetGroupDashboard(int groupId)
//        {
//            try
//            {
//                var userIdClaim = User.FindFirst("UserId")?.Value;

//                if (!int.TryParse(userIdClaim, out int currentUserId))
//                {
//                    return Unauthorized(new
//                    {
//                        message = "Invalid user authentication."
//                    });
//                }

//                var group = await _context.GroupsUsers
//                    .FirstOrDefaultAsync(g => g.Id == groupId);

//                if (group == null)
//                {
//                    return NotFound(new
//                    {
//                        message = "Group not found."
//                    });
//                }

//                var isMember = await _context.GroupMembers
//                    .AnyAsync(gm =>
//                        gm.GroupId == groupId &&
//                        gm.UserId == currentUserId);

//                var isCreator = group.CreatedBy == currentUserId;

//                if (!isMember && !isCreator)
//                {
//                    return Forbid();
//                }

//                var members = await (
//                    from gm in _context.GroupMembers
//                    join u in _context.Users
//                        on gm.UserId equals u.Id into userJoin
//                    from u in userJoin.DefaultIfEmpty()
//                    where gm.GroupId == groupId
//                    select new
//                    {
//                        id = gm.Id,
//                        userId = gm.UserId,
//                        name = u != null
//                            ? (!string.IsNullOrWhiteSpace(gm.Name)
//                                ? gm.Name
//                                : (u.FirstName + " " + u.LastName).Trim())
//                            : gm.Name,
//                        phone = u != null
//                            ? u.PhoneNumber
//                            : gm.Phone,
//                        role = gm.Role,
//                        isRegistered = gm.UserId != null
//                    }
//                ).ToListAsync();

//                var tasks = await (
//                    from t in _context.Tasks
//                    join creator in _context.Users
//                        on t.CreatedBy equals creator.Id into creatorJoin
//                    from creator in creatorJoin.DefaultIfEmpty()

//                    join assigned in _context.Users
//                        on t.AssignedTo equals assigned.Id into assignedJoin
//                    from assigned in assignedJoin.DefaultIfEmpty()

//                    where t.GroupId == groupId

//                    select new
//                    {
//                        id = t.Id,
//                        title = t.Title,
//                        description = t.Description,
//                        isTimeBased = t.IsTimeBased,

//                        dueDate = t.DueDate,
//                        dueTime = t.DueTime,

//                        groupId = t.GroupId,

//                        createdBy = t.CreatedBy,
//                        createdByName = creator != null
//                            ? (creator.FirstName + " " + creator.LastName).Trim()
//                            : "",

//                        assignedTo = t.AssignedTo,
//                        assignedToName = assigned != null
//                            ? (assigned.FirstName + " " + assigned.LastName).Trim()
//                            : "",

//                        status = t.Status,

//                        latitude = t.Latitude,
//                        longitude = t.Longitude,

//                        geofenceRadiusMeters =
//                            t.GeofenceRadiusMeters,

//                        geofenceEnabled =
//                            t.GeofenceEnabled,

//                        createdAt = t.CreatedAt,
//                        updatedAt = t.UpdatedAt
//                    }
//                )
//                .OrderByDescending(t => t.createdAt)
//                .ToListAsync();

//                var taskIds = tasks
//                    .Select(t => t.id)
//                    .ToList();

//                var mentions = await (
//                    from tm in _context.TaskMentions
//                    join u in _context.Users
//                        on tm.MentionedUserId equals u.Id
//                    where taskIds.Contains(tm.TaskId)
//                    select new
//                    {
//                        taskId = tm.TaskId,
//                        mentionedUserId = tm.MentionedUserId,
//                        mentionedUserName =
//                            (u.FirstName + " " + u.LastName).Trim(),
//                        mentionedAt = tm.MentionedAt
//                    }
//                ).ToListAsync();

//                var activityRows = await (
//                    from n in _context.Notifications
//                    join s in _context.Users
//                        on n.SenderId equals s.Id into senderJoin
//                    from s in senderJoin.DefaultIfEmpty()
//                    where taskIds.Contains(n.TaskId)
//                    orderby n.SentAt descending
//                    select new
//                    {
//                        id = n.Id,
//                        taskId = n.TaskId,
//                        taskTitle = n.Task.Title,
//                        type = n.Type,
//                        message = n.Message,
//                        senderId = n.SenderId,
//                        senderName = s != null
//                            ? (s.FirstName + " " + s.LastName).Trim()
//                            : null,
//                        isRead = n.IsRead,
//                        sentAt = n.SentAt
//                    })
//                    .Take(60)
//                    .ToListAsync();

//                var recentActivity = activityRows
//                    .GroupBy(a => new
//                    {
//                        a.taskId,
//                        a.type,
//                        a.senderId,
//                        a.message
//                    })
//                    .Select(g => g.First())
//                    .OrderByDescending(a => a.sentAt)
//                    .Take(15)
//                    .ToList();

//                var taskResult = tasks.Select(t => new
//                {
//                    t.id,
//                    t.title,
//                    t.description,
//                    t.isTimeBased,
//                    t.dueDate,
//                    t.dueTime,
//                    t.groupId,
//                    t.createdBy,
//                    t.createdByName,
//                    t.assignedTo,
//                    t.assignedToName,
//                    t.status,
//                    t.latitude,
//                    t.longitude,
//                    t.geofenceRadiusMeters,
//                    t.geofenceEnabled,
//                    t.createdAt,
//                    t.updatedAt,

//                    mentions = mentions
//                        .Where(m => m.taskId == t.id)
//                        .Select(m => new
//                        {
//                            m.mentionedUserId,
//                            m.mentionedUserName,
//                            m.mentionedAt
//                        })
//                        .ToList()
//                }).ToList();

//                var pendingCount = taskResult.Count(t =>
//                    !string.Equals(
//                        t.status,
//                        "Done",
//                        StringComparison.OrdinalIgnoreCase));

//                var completedCount = taskResult.Count(t =>
//                    string.Equals(
//                        t.status,
//                        "Done",
//                        StringComparison.OrdinalIgnoreCase));

//                return Ok(new
//                {
//                    groupId = group.Id,
//                    groupName = group.Name,
//                    isCreator = isCreator,
//                    createdBy = group.CreatedBy,

//                    totalMembers = members.Count,

//                    members = members,

//                    totalTasks = taskResult.Count,

//                    pendingTasks = pendingCount,

//                    completedTasks = completedCount,

//                    tasks = taskResult,

//                    recentActivity = recentActivity
//                });
//            }
//            catch (Exception ex)
//            {
//                Console.WriteLine(
//                    "GetGroupDashboard Error: " +
//                    ex.ToString());

//                return StatusCode(500, new
//                {
//                    message = "Failed to load group dashboard.",
//                    error = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpPost("group/{id}/leave")]
//        public async Task<IActionResult> LeaveGroup(int id)
//        {
//            try
//            {
//                var userId = GetCurrentUserId();
//                if (userId == null)
//                {
//                    return Unauthorized(new { success = false, message = "User is not authenticated." });
//                }

//                var group = await _context.GroupsUsers
//                    .AsNoTracking()
//                    .FirstOrDefaultAsync(g => g.Id == id);

//                if (group == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        code = "GROUP_NOT_FOUND",
//                        message = "Group not found."
//                    });
//                }

//                if (group.CreatedBy == userId.Value)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        code = "CREATOR_CANNOT_LEAVE",
//                        message = "The group creator cannot exit. Delete the group instead."
//                    });
//                }

//                var isMember = await _context.GroupMembers
//                    .AnyAsync(m => m.GroupId == id && m.UserId == userId.Value);

//                if (!isMember)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        code = "NOT_A_MEMBER",
//                        message = "You are not a member of this group."
//                    });
//                }

//                await using var transaction = await _context.Database.BeginTransactionAsync();

//                await _context.Tasks
//                    .Where(t => t.GroupId == id &&
//                                t.AssignedTo == userId.Value &&
//                                t.Status != "Done")
//                    .ExecuteUpdateAsync(s => s
//                        .SetProperty(t => t.AssignedTo, (int?)null)
//                        .SetProperty(t => t.UpdatedAt, DateTime.Now));

//                await _context.GroupMembers
//                    .Where(m => m.GroupId == id && m.UserId == userId.Value)
//                    .ExecuteDeleteAsync();

//                await transaction.CommitAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "You left the group.",
//                    groupId = id
//                });
//            }
//            catch (Exception ex)
//            {
//                Console.WriteLine("LeaveGroup Error: " + ex.Message);
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "Failed to leave group."
//                });
//            }
//        }

//    }

//    public class SnoozeTaskRequest
//    {
//        public int MinutesToSnooze { get; set; }
//    }

//    public class MentionUserRequest
//    {
//        public List<int> MentionedUserIds { get; set; } = new List<int>();
//    }
//}
//>>>>>>> b33a215342458c28bbd01d71ee1413fc82a34541
