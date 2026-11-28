namespace App.Data {
    public class TimesheetStore {
        public void Save() {
            var approval = new App.Services.ApprovalService();
            approval.Notify();
        }
    }
    public class AuditLog {
        public void Write() {
            // App.Services.TimesheetService in a comment must not be an edge.
            string text = "App.Services.TimesheetService in a string must not be an edge";
        }
    }
}
