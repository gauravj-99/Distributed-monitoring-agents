import { HttpInterceptorFn } from '@angular/common/http';
import { from, switchMap } from 'rxjs';
import { environment } from '../environments/environment';
import { AuthenticationService } from './authentication.service';
import { inject } from '@angular/core';

export const authInterceptor: HttpInterceptorFn = (request, next) => {
  if (!request.url.startsWith(environment.apiBaseUrl)) {
    return next(request);
  }

  const authentication = inject(AuthenticationService);
  return from(authentication.acquireToken()).pipe(
    switchMap((accessToken) =>
      next(
        request.clone({
          setHeaders: { Authorization: `Bearer ${accessToken}` },
        }),
      ),
    ),
  );
};
