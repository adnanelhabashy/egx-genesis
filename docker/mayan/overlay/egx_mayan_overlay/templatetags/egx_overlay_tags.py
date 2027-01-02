import datetime

from django.template import Library
from django.utils import timezone
from django.utils.translation import gettext as _

register = Library()


@register.simple_tag(name='egx_created_choices')
def tag_egx_created_choices(selected):
    """The list filter's date choices, as queries on the search field `datetime_created`."""
    today = timezone.localdate()
    choices = [
        {'value': '>={}'.format(today - datetime.timedelta(days=days)), 'label': label}
        for days, label in (
            (0, _('Today')), (6, _('Last 7 days')), (29, _('Last 30 days'))
        )
    ]
    # A bookmarked link can hold an older date: keep showing what is being filtered.
    if selected and selected not in [choice['value'] for choice in choices]:
        choices.append({'value': selected, 'label': selected})
    return choices
