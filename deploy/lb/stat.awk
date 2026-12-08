# Reads HAProxy's "show stat" CSV on stdin and prints one line per server:
#
#   <backend>/<server> <status> <current sessions>
#
# The status column carries a transition suffix ("UP 1/2"), which is dropped. Pass
# -v host=<name> to print only that server. Shared by deploy/deploy-host.sh and the two-host
# proof, so both read the load balancer the same way.
NR == 1 {
    for (i = 1; i <= NF; i++) {
        key = $i
        sub(/^# /, "", key)
        column[key] = i
    }
    next
}
$column["svname"] == "" || $column["svname"] == "FRONTEND" || $column["svname"] == "BACKEND" { next }
host != "" && $column["svname"] != host { next }
{
    status = $column["status"]
    split(status, parts, " ")
    print $column["pxname"] "/" $column["svname"], parts[1], $column["scur"]
}
