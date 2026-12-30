(function(api, alias, dispatch, camelCase, legacy, processId) {
    const bound = new Map();

    function request(operation, ...args) {
        return dispatch(operation, ...args).then(response => {
            if (!response.success) throw response.value;
            return response.value;
        });
    }

    function install(descriptor, cached, notifications) {
        const [name, id, methods] = descriptor;
        const value = {};
        for (const method of methods) {
            Object.defineProperty(value, method, {
                value: (...args) => request('invoke', id, method, args), enumerable: true
            });
        }
        Object.defineProperty(globalThis, name, { value, configurable: true, writable: true, enumerable: true });
        bound.set(name, value);
        notifications.push([name, true, cached]);
    }

    function isBound(name) {
        return bound.has(name) && globalThis[name] === bound.get(name);
    }

    async function bind(options, ...names) {
        if (typeof options === 'string') names.unshift(options);
        const ignoreCache = options?.IgnoreCache === true || options?.ignoreCache === true;
        const notify = options?.NotifyIfAlreadyBound === true || options?.notifyIfAlreadyBound === true;
        names = [...new Set(names.filter(name => typeof name === 'string'))];
        const notifications = [];
        const requested = names.filter(name => ignoreCache || !isBound(name));
        if (notify && !ignoreCache) {
            for (const name of names.filter(isBound)) notifications.push([name, true, true]);
        }
        if (names.length > 0 && requested.length === 0) {
            if (notifications.length > 0) dispatch('bound', notifications);
            return { Success: false, Count: 0, Message: 'Object(s) already bound' };
        }
        const cached = new Map();
        if (!ignoreCache) {
            for (const name of requested) {
                const descriptor = dispatch('cached', name);
                if (descriptor !== null) cached.set(name, descriptor);
            }
        }
        const remaining = requested.filter(name => !cached.has(name));
        const descriptors = names.length === 0 || remaining.length > 0 ? await request('bind', remaining) : [];
        let count = 0;
        for (const descriptor of cached.values()) {
            install(descriptor, true, notifications);
            count++;
        }
        for (const descriptor of descriptors) {
            install(descriptor, false, notifications);
            count++;
        }
        if (notifications.length > 0) dispatch('bound', notifications);
        return { Success: count > 0, Count: count, Message: count > 0 ? 'OK' : 'Zero objects bounds' };
    }

    function deleteBoundObject(name) {
        if (!isBound(name)) return false;
        bound.delete(name);
        return delete globalThis[name];
    }
    function installApi(target, camel) {
        const member = name => camel ? name : name[0].toUpperCase() + name.slice(1);
        target[member('postMessage')] = value => {
            dispatch('post', value);
            return null;
        };
        target[member('bindObjectAsync')] = bind;
        target[member('deleteBoundObject')] = deleteBoundObject;
        target[member('removeObjectFromCache')] = name => dispatch('remove', name);
        target[member('isObjectCached')] = name => dispatch('has', name);
        target[member('renderProcessId')] = processId;
    }
    installApi(api, camelCase);
    if (alias !== null) installApi(alias, false);
    for (const descriptor of legacy) {
        install(descriptor, false, []);
    }
})
