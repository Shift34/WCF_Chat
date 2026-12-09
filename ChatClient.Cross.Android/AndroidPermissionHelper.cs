using Android;
using Android.App;
using Android.Content.PM;
using AndroidX.Core.App;
using AndroidX.Core.Content;

namespace ChatClient.Cross.Android
{
    public static class AndroidPermissionHelper
    {
        private const int RequestCode = 40210;
        private static readonly string[] Required =
        {
            Manifest.Permission.RecordAudio,
            Manifest.Permission.Camera
        };

        public static void Ensure(Activity activity)
        {
            if (activity == null)
                return;

            var missing = new List<string>();
            foreach (string permission in Required)
            {
                if (ContextCompat.CheckSelfPermission(activity, permission) != Permission.Granted)
                    missing.Add(permission);
            }

            if (missing.Count > 0)
                ActivityCompat.RequestPermissions(activity, missing.ToArray(), RequestCode);
        }
    }
}