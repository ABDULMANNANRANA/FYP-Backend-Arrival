namespace TODOLISTAPI.Models;

/// <summary>One isolated simulation run for a group arrival task.</summary>
public partial class TaskDemoTrip
{
    public int TaskId { get; set; }
    public bool IsRunning { get; set; }
    public bool ArrivalNotified { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public virtual Task Task { get; set; } = null!;
    public virtual ICollection<TaskDemoTripMember> Members { get; set; } = new List<TaskDemoTripMember>();
}

/// <summary>Simulated member positions; never shares columns with real GPS.</summary>
public partial class TaskDemoTripMember
{
    public int Id { get; set; }
    public int TaskId { get; set; }
    public int UserId { get; set; }
    public decimal Latitude { get; set; }
    public decimal Longitude { get; set; }
    public double DistanceMeters { get; set; }
    public bool HasArrived { get; set; }
    public bool IsRunning { get; set; }
    public DateTime? ArrivedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public virtual TaskDemoTrip Trip { get; set; } = null!;
    public virtual User User { get; set; } = null!;
}
